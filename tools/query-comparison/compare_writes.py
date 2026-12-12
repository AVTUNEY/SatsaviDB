"""Compares whole databases after random writes in SatsaviDB and SQLite.

Usage: compare_writes.py FIRST_SEED LAST_SEED
Environment: SATSAVI (console binary), RESULTS (output file), JOBS (processes), STATEMENTS (per seed), TIMEOUT.
Every seed creates tables with constraints, foreign keys, triggers, views and indexes, then runs random writes,
transactions and schema changes. After every statement the result, the error, the change counters and the contents of
all tables are compared. Half of the seeds use a file that is closed and reopened several times.
Exit code 1 means at least one difference. A seed stops at its first difference, because later states depend on it.
When a BEFORE trigger changes its own table SQLite does not define the result, and only integrity checks are compared.
Known SQLite defects are avoided: NOT IN over a DESC index with NULLs, REPLACE into a child with ON DELETE SET NULL, and
rows kept after "datatype mismatch", and SET NULL together with triggers on the same tables.
excluded.s is only stored in s: SQLite gives it without the affinity of its column. UPDATE OR REPLACE is avoided with
extra unique indexes, where SQLite can fail with an unrelated UNIQUE error.
Foreign keys are not switched on over rows that already violate them, because SQLite then offsets old against new violations.
Statements whose result depends on the order in which rows are visited are avoided or only checked for integrity.
total_changes() and last_insert_rowid() are not compared once a statement failed: SQLite leaves them where its program stopped.
"""
import json, os, random, re, shutil, sqlite3, subprocess, sys, tempfile
from concurrent.futures import ProcessPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
BIN = os.environ.get("SATSAVI", os.path.join(REPO, "src/SatsaviDB.Console/bin/Release/net10.0/satsavi"))
RESULTS = os.environ.get("RESULTS", os.path.join(REPO, "artifacts/write-comparison.json"))
STATEMENTS = int(os.environ.get("STATEMENTS", "60"))
TIMEOUT = int(os.environ.get("TIMEOUT", "60"))


KEYS = {"p": ("id", "k"), "c": ("id", "a", "b"), "w": ("x", "y"), "g": ("m",)}


class Table:
    def __init__(self, name, columns, rowid=True, generated=(), conflict_targets=()):
        self.name, self.columns, self.rowid = name, columns, rowid
        self.generated, self.conflict_targets = set(generated), list(conflict_targets)

    def writable(self):
        return [c for c in self.columns if c not in self.generated]


class Generator:
    def __init__(self, seed):
        self.random = random.Random(seed)
        self.tables, self.views, self.setup = [], [], []
        self.indexes, self.added, self.in_transaction, self.savepoints = 0, 0, False, 0
        self.undefined = False

    def pick(self, *options):
        return self.random.choice(options)

    def chance(self, probability):
        return self.random.random() < probability

    def value(self):
        kind = self.random.random()
        if kind < .5: return str(self.random.randint(-1, 8))
        if kind < .62: return "NULL"
        if kind < .72: return self.pick("0.5", "1.5", "2.0", "-3.25", "1e3")
        if kind < .95: return self.pick("'a'", "'A'", "'b'", "'ab'", "'3'", "'2.0'", "''", "'x y'")
        return self.pick("x'61'", "x''", "x'6162'")

    def expression(self, table, prefix=""):
        column = prefix + self.pick(*table.columns)
        kind = self.random.random()
        if kind < .35: return self.value()
        if kind < .6: return column
        if kind < .8: return f"{column} {self.pick('+', '-', '*')} {self.random.randint(0, 3)}"
        if kind < .9: return f"ifnull({column}, {self.value()})"
        return f"CASE WHEN {column} > 2 THEN {self.value()} ELSE {column} END"

    def condition(self, table, depth=0):
        column = self.pick(*table.columns)
        kind = self.random.random()
        if depth < 2 and kind < .25:
            return f"({self.condition(table, depth + 1)} {self.pick('AND', 'OR')} {self.condition(table, depth + 1)})"
        if kind < .65: return f"{column} {self.pick('=', '=', '<', '>', '<=', '>=', '<>')} {self.value()}"
        if kind < .75: return f"{column} IS {self.pick('', 'NOT ')}NULL"
        if kind < .85: return f"{column} IN ({self.value()}, {self.value()})"
        if kind < .92: return f"{column} BETWEEN {self.random.randint(-1, 3)} AND {self.random.randint(2, 8)}"
        other = self.pick(*self.tables)
        return f"{column} {self.pick('', 'NOT ')}IN (SELECT {self.pick(*other.columns)} FROM {other.name})"

    def create(self):
        self.foreign_keys = self.pick(0, 1, 1)
        self.setup += [f"PRAGMA foreign_keys = {self.foreign_keys}", f"PRAGMA recursive_triggers = {self.pick(0, 0, 1)}"]
        parent_key = self.pick("", " NOT NULL")
        self.setup.append(
            f"CREATE TABLE p(id INTEGER PRIMARY KEY{self.pick('', ' AUTOINCREMENT')}, k INTEGER{parent_key} UNIQUE, "
            f"s TEXT{self.pick('', ' COLLATE NOCASE')} DEFAULT 'd', v)")
        self.tables.append(Table("p", ["id", "k", "s", "v"], conflict_targets=["id", "k"]))
        action = lambda: self.pick("", "CASCADE", "SET NULL", "SET DEFAULT", "RESTRICT", "NO ACTION")
        clause = "".join(f" ON {event} {name}" for event in ("DELETE", "UPDATE") if (name := action()))
        self.sets_null = "SET NULL" in clause
        deferred = self.pick("", "", " DEFERRABLE INITIALLY DEFERRED")
        check = self.pick("", "", ", CHECK (a IS NULL OR a < 8)", ", CONSTRAINT small CHECK (b <> 3)")
        self.setup.append(
            f"CREATE TABLE c(id INTEGER PRIMARY KEY, pid INTEGER DEFAULT {self.pick('1', 'NULL')} REFERENCES p({self.pick('id', 'k')}){clause}{deferred}, "
            f"a INTEGER, b{self.pick('', ' NOT NULL DEFAULT 0', ' REAL')}{check}{self.pick('', ', UNIQUE (a, b)')})")
        unique = ["id"] + (["a, b"] if "UNIQUE (a, b)" in self.setup[-1] else [])
        self.tables.append(Table("c", ["id", "pid", "a", "b"], conflict_targets=unique))
        if self.chance(.5):
            self.setup.append("CREATE TABLE w(x INTEGER, y TEXT, z, PRIMARY KEY (x, y)) WITHOUT ROWID")
            self.tables.append(Table("w", ["x", "y", "z"], rowid=False, conflict_targets=["x, y"]))
        if self.chance(.5):
            stored = self.pick("VIRTUAL", "STORED")
            self.setup.append(f"CREATE TABLE g(m INTEGER, n TEXT, q AS (m * 2) {stored}, r AS (n || '!') VIRTUAL{self.pick('', ', UNIQUE (q)')})")
            self.tables.append(Table("g", ["m", "n", "q", "r"], generated=["q", "r"]))
        self.setup.append("CREATE TABLE log(entry)")
        for table in self.tables:
            for _ in range(self.pick(0, 1, 1, 2)): self.setup.append(self.create_index(table))
        for table in list(self.tables):
            for timing in ("BEFORE", "AFTER"):
                for event in ("INSERT", "UPDATE", "DELETE"):
                    if self.sets_null and table.name in ("p", "c"): continue
                    if self.chance(.16): self.setup.append(self.create_trigger(table, timing, event))
        if self.chance(.4): self.create_view()
        for table in list(self.tables):
            for _ in range(self.pick(1, 2)): self.setup.append(self.insert(table, plain=True))

    def create_index(self, table):
        self.indexes += 1
        columns = self.random.sample(table.columns, self.pick(1, 1, 2))
        unique = "UNIQUE " if self.chance(.12) else ""
        partial = f" WHERE {self.pick(*table.columns)} IS NOT NULL" if not unique and self.chance(.15) else ""
        parts = ", ".join(c + self.pick("", "", " DESC" if c != columns[0] else "", " COLLATE NOCASE") for c in columns)
        return f"CREATE {unique}INDEX i{self.indexes} ON {table.name}({parts}){partial}"

    def create_trigger(self, table, timing, event):
        rows = [r for r in ("old", "new") if (r == "old") != (event == "INSERT") or event == "UPDATE"]
        shown = " || '|' || ".join(f"ifnull({row}.{column}, 'null')" for row in rows for column in table.columns)
        body = [f"INSERT INTO log VALUES ('{table.name} {timing} {event} ' || {shown});"]
        row = self.pick(*rows)
        if self.chance(.3):
            other = self.pick(*self.tables)
            target = self.pick(*other.writable())
            self.undefined |= other is table and (timing == "BEFORE" or table.name == "w")
            self.undefined |= self.changes_depend_on_order(other, target) or table.name == "w"
            body.append(f"UPDATE {other.name} SET {target} = {target} + 1 WHERE {self.pick(*other.columns)} = {row}.{self.pick(*table.columns)};")
        if self.chance(.25):
            other = self.pick(*self.tables)
            self.undefined |= other is table or table.name == "w"
            body.append(f"INSERT INTO log SELECT '{table.name} sees ' || count(*) FROM {other.name} WHERE {self.pick(*other.columns)} {self.pick('=', '<', 'IS NOT')} {row}.{self.pick(*table.columns)}"
                        f"{self.pick('', f' OR {row}.{self.pick(*table.columns)} IN (1, 2, {self.value()})')};")
        if self.chance(.15):
            other = self.pick(*self.tables)
            self.undefined |= other is table and (timing == "BEFORE" or table.name == "w")
            body.append(f"DELETE FROM {other.name} WHERE {self.pick(*other.columns)} = {row}.{self.pick(*table.columns)} AND {self.condition(other, 2)};")
        if self.chance(.12):
            self.undefined |= table.name == "w"
            body.append(f"SELECT RAISE({self.pick('ABORT', 'FAIL', 'ROLLBACK')}, 'stopped') WHERE {row}.{self.pick(*table.columns)} = {self.random.randint(0, 8)};")
        if timing == "BEFORE" and self.chance(.12):
            body.append(f"SELECT RAISE(IGNORE) WHERE {row}.{self.pick(*table.columns)} = {self.random.randint(0, 8)};")
        when = f" WHEN {row}.{self.pick(*table.columns)} {self.pick('>', '<', 'IS NOT')} {self.value()}" if self.chance(.3) else ""
        columns = f" OF {self.pick(*table.writable())}" if event == "UPDATE" and self.chance(.3) else ""
        return f"CREATE TRIGGER {table.name}_{timing}_{event} {timing} {event}{columns} ON {table.name}{when} BEGIN {' '.join(body)} END"

    def changes_depend_on_order(self, table, column):
        """A trigger that changes a unique value fails or not depending on which row fired it first."""
        return column in KEYS[table.name] or any(
            "UNIQUE" in text and re.search(rf" ON {table.name}\(.*\b{column}\b", text) for text in self.setup if text.startswith("CREATE UNIQUE INDEX"))

    def create_view(self):
        self.setup.append("CREATE VIEW both AS SELECT c.id AS cid, c.a AS a, p.s AS s FROM c JOIN p ON p.id = c.pid")
        self.setup.append("CREATE TRIGGER both_insert INSTEAD OF INSERT ON both BEGIN INSERT INTO c(id, a, b) VALUES (new.cid, new.a, 1); END")
        self.setup.append("CREATE TRIGGER both_update INSTEAD OF UPDATE ON both BEGIN UPDATE c SET a = new.a WHERE id = old.cid; END")
        self.setup.append("CREATE TRIGGER both_delete INSTEAD OF DELETE ON both BEGIN DELETE FROM c WHERE id = old.cid; END")
        self.views.append(Table("both", ["cid", "a", "s"]))

    def conflict(self):
        return self.pick("", "", "", " OR IGNORE", " OR REPLACE", " OR ABORT", " OR FAIL", " OR ROLLBACK")

    def returning(self, table):
        return f" RETURNING {self.pick('*', self.pick(*table.columns), self.expression(table))}" if self.chance(.2) else ""

    def insert(self, table, plain=False):
        writable = table.writable()
        if not plain and self.chance(.05): return f"INSERT INTO {table.name} DEFAULT VALUES"
        columns = writable if self.chance(.6) else self.random.sample(writable, self.random.randint(1, len(writable)))
        conflict = "" if plain else self.conflict()
        if conflict == " OR REPLACE" and table.name == "c": conflict = " OR ABORT"
        if plain: conflict = " OR IGNORE"
        if not plain and self.chance(.15):
            source = self.pick(*self.tables)
            picked = ", ".join("NULL" if column == "id" else self.expression(source) for column in columns)
            order = ", ".join(str(i + 1) for i in range(len(columns)))
            return f"INSERT{conflict} INTO {table.name}({', '.join(columns)}) SELECT {picked} FROM {source.name} WHERE {self.condition(source)} ORDER BY {order} LIMIT 5"
        keeps_rows = self.chance(.9) or (not conflict and bool(table.conflict_targets)) or conflict in (" OR IGNORE", " OR FAIL", " OR REPLACE", " OR ROLLBACK")
        entry = lambda column: str(self.random.randint(0, 9)) if column == "id" and keeps_rows else self.value()
        rows = ", ".join("(" + ", ".join(entry(column) for column in columns) + ")" for _ in range(self.pick(1, 1, 2, 4) if not plain else 5))
        text = f"INSERT{conflict} INTO {table.name}({', '.join(columns)}) VALUES {rows}"
        if not plain and not conflict and table.conflict_targets and self.chance(.35):
            target = self.pick("", *[f"({t})" for t in table.conflict_targets])
            if not target or self.chance(.3): text += f" ON CONFLICT{target} DO NOTHING"
            else:
                column = self.pick(*writable)
                value = self.pick(f"excluded.{self.pick(*(c for c in writable if c != 's'))}" if column != "s" else "excluded.s", self.expression(table, f"{table.name}."))
                where = f" WHERE {table.name}.{self.pick(*table.columns)} IS NOT {self.value()}" if self.chance(.3) else ""
                text += f" ON CONFLICT{target} DO UPDATE SET {column} = {value}{where}"
        return text + ("" if plain else self.returning(table))

    def update(self, table):
        columns = self.random.sample(table.writable(), self.pick(1, 1, min(2, len(table.writable()))))
        values = [f"{c} = {self.pick('id + 1', str(self.random.randint(0, 9))) if c == 'id' else self.expression(table)}" for c in columns]
        assignments = ", ".join(values)
        conflict = self.conflict()
        if conflict == " OR REPLACE" and any(text.startswith("CREATE UNIQUE INDEX") for text in self.setup): conflict = ""
        where = f" WHERE {self.condition(table)}" if self.chance(.9) else ""
        depends_on_order = any(self.changes_depend_on_order(table, column) for column in columns)
        if conflict in (" OR IGNORE", " OR REPLACE", " OR FAIL") or depends_on_order:
            where = f" WHERE {table.columns[0]} = {self.random.randint(0, 8)}"
            if table.name == "w": where += f" AND y = {self.value()}"
            if table.name == "g": where = " WHERE rowid = (SELECT max(rowid) FROM g)"
        if not conflict and not depends_on_order and self.chance(.1):
            source = self.pick(*self.tables)
            if source is not table:
                return (f"UPDATE {table.name} SET {columns[0]} = f.m FROM (SELECT {source.columns[0]} AS j, max({self.pick(*source.columns)}) AS m "
                        f"FROM {source.name} GROUP BY 1) AS f WHERE f.j = {table.name}.{self.pick(*table.columns)}")
        return f"UPDATE{conflict} {table.name} SET {assignments}{where}{self.returning(table)}"

    def statement(self):
        kind = self.random.random()
        table = self.pick(*self.tables)
        if self.views and kind < .05:
            view = self.views[0]
            return self.pick(f"INSERT INTO both(cid, a) VALUES ({self.value()}, {self.value()})", f"UPDATE both SET a = {self.value()} WHERE {self.condition(view)}",
                             f"DELETE FROM both WHERE {self.condition(view)}")
        if kind < .4: return self.insert(table)
        if kind < .63: return self.update(table)
        if kind < .75: return f"DELETE FROM {table.name} WHERE {self.condition(table)}{self.returning(table)}"
        if kind < .91: return self.transaction()
        return self.schema_change(table)

    def transaction(self):
        if not self.in_transaction:
            self.in_transaction = True
            return self.pick("BEGIN", "BEGIN IMMEDIATE", "SAVEPOINT outermost")
        kind = self.random.random()
        if kind < .3:
            self.savepoints += 1
            return f"SAVEPOINT s{self.random.randint(1, 2)}"
        if kind < .5: return f"ROLLBACK TO s{self.random.randint(1, 2)}"
        if kind < .62: return f"RELEASE s{self.random.randint(1, 2)}"
        self.in_transaction = False
        return self.pick("COMMIT", "COMMIT", "ROLLBACK")

    def schema_change(self, table):
        kind = self.random.random()
        if kind < .3: return self.create_index(table)
        if kind < .5: return f"DROP INDEX IF EXISTS i{self.random.randint(1, max(1, self.indexes))}"
        if kind < .62: return self.pick("REINDEX", "ANALYZE", "VACUUM")
        if kind < .72: return f"PRAGMA foreign_keys = {self.foreign_keys}"
        if kind < .82 and table.name != "g" and self.added < 2:
            self.added += 1
            column = f"extra{self.added}"
            table.columns.append(column)
            return f"ALTER TABLE {table.name} ADD COLUMN {column} {self.pick('', 'TEXT DEFAULT ' + chr(39) + 'new' + chr(39), 'INTEGER DEFAULT 7', 'INTEGER NOT NULL DEFAULT 1')}"
        if kind < .9: return f"CREATE TABLE IF NOT EXISTS copy{self.random.randint(1, 2)} AS SELECT * FROM {table.name} WHERE {self.condition(table)}"
        return f"DROP TABLE IF EXISTS copy{self.random.randint(1, 2)}"


def show(value):
    if value is None: return "NULL"
    if isinstance(value, float): return "%.10g" % (value or 0.0)
    if isinstance(value, bytes): return value.decode("utf-8", "replace")
    return str(value)


def normalize(line):
    return re.sub(r"-?\d+(\.\d+([eE][+-]?\d+)?|[eE]-\d+)", lambda m: "%.10g" % (float(m.group(0)) or 0.0), re.sub(r"(?<![\w.])-0(?![\w.])", "0", line))


def run_sqlite(sessions, path):
    outputs = []
    for number, session in enumerate(sessions):
        connection = sqlite3.connect(path, isolation_level=None)
        for text in session:
            try:
                outputs.append(sorted(normalize("|".join(show(v) for v in row)) for row in connection.execute(text).fetchall() if len(row) > 1 or show(row[0])))
            except sqlite3.Error as error:
                outputs.append(["ERROR " + str(error)])
        connection.close()
    return outputs


def run_satsavi(sessions, path):
    outputs = []
    for session in sessions:
        script = "\n".join(f"SELECT '#{i}';\n{text};" for i, text in enumerate(session)) + "\nSELECT '#end';\n"
        process = subprocess.Popen([BIN, "--list", "--no-header", path], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                   stderr=subprocess.STDOUT, text=True, errors="replace")
        ended = "CRASH"
        try:
            output, _ = process.communicate(script, timeout=TIMEOUT)
        except subprocess.TimeoutExpired:
            process.kill()
            output, _ = process.communicate()
            ended = "HANG"
        parts = re.split(r"(?m)^#(\d+|end)\n", output)[1:]
        found = {parts[i]: parts[i + 1] for i in range(0, len(parts), 2)}
        for i in range(len(session)):
            if str(i) not in found or (str(i + 1) not in found and "end" not in found):
                outputs.append([ended, found.get(str(i), "")[:600]])
                return outputs
            text = found[str(i)]
            error = re.search(r"(?ms)^Error: (.*?)\n*\Z", text)
            outputs.append(["ERROR " + error.group(1)] if error else sorted(normalize(line) for line in text.split("\n") if line))
    return outputs


def is_error(output):
    return bool(output) and output[0].startswith("ERROR ")


def table_checks(statements):
    """Queries that show the whole database; columns added later are read through SELECT *."""
    names = re.findall(r"CREATE TABLE (?!log|copy)(\w+)\(", "\n".join(statements))
    last_rowid = "" if "VACUUM" in statements else ", last_insert_rowid()"
    return [f"SELECT changes(), total_changes(){last_rowid}", "SELECT quote(entry) FROM log"] + \
        [f"SELECT '{name}', typeof(x.{first}), x.* FROM {name} x" for name, first in ((n, {"w": "x", "g": "m"}.get(n, "id")) for n in names)]


def build_sessions(statements, breaks, journal):
    first_write = next((i for i, s in enumerate(statements) if not s.startswith(("PRAGMA", "CREATE"))), len(statements))
    checks = table_checks(statements)
    pragmas = [s for s in statements[:2] if s.startswith("PRAGMA")]
    sessions, origin, current = [], [], []
    if journal: current.append(f"PRAGMA journal_mode = {journal}"); origin.append((-1, "journal"))
    for i, text in enumerate(statements):
        if i in breaks:
            sessions.append(current)
            current = [p for p in pragmas]
            origin += [(i, p) for p in pragmas]
            for check in ["PRAGMA integrity_check"] + checks[1:]:
                current.append(check); origin.append((i, "after reopening: " + check))
        current.append(text); origin.append((i, text))
        if i >= first_write:
            for check in checks: current.append(check); origin.append((i, check))
    for check in ("PRAGMA integrity_check", "PRAGMA foreign_key_check"): current.append(check); origin.append((len(statements) - 1, check))
    sessions.append(current)
    return sessions, origin


def evaluate(seed, generator, statements, breaks, journal):
    difference = first_difference(statements, breaks, journal, generator.undefined)
    return None if difference is None else dict(
        difference, seed=seed, statements=statements, breaks=breaks, journal=journal, undefined=generator.undefined)


def first_difference(statements, breaks, journal, undefined=False):
    sessions, origin = build_sessions(statements, breaks, journal)
    folder = tempfile.mkdtemp(prefix="writes-")
    try:
        in_file = bool(breaks) or journal is not None
        expected = run_sqlite(sessions, os.path.join(folder, "sqlite.db") if in_file else ":memory:")
        actual = run_satsavi(sessions, os.path.join(folder, "satsavi.db") if in_file else ":memory:")
    finally:
        shutil.rmtree(folder, ignore_errors=True)
    failed_before = failed_now = False
    for (position, text), wanted, got in zip(origin, expected, actual):
        if text.startswith("SELECT changes()") and wanted != got and not is_error(got):
            if failed_now or (failed_before and wanted[0].split("|")[0] == got[0].split("|")[0]): continue
        elif text == statements[max(position, 0)] and not text.startswith("SELECT"):
            failed_now = is_error(wanted)
            failed_before |= failed_now
        if any("too many levels" in row for row in wanted + got): return None
        if wanted == got or text == "journal": continue
        if all(is_error(rows) and any(text in rows[0] for text in ("UNIQUE constraint failed", "no such column: extra")) for rows in (wanted, got)): continue
        if is_error(got) and re.search(r"no such column: (\w+\.)?extra", got[0]) and " ON CONFLICT" in text: return None
        if undefined and "integrity_check" not in text and got[:1] not in (["HANG"], ["CRASH"]): continue
        kind = "message" if is_error(wanted) and is_error(got) else "result"
        return {"position": position, "check": text, "statement": statements[max(position, 0)], "expected": wanted, "actual": got, "kind": kind}
    return None


def compare(seed):
    generator = Generator(seed)
    generator.create()
    reopen = generator.chance(.5)
    journal = generator.pick("delete", "wal", "truncate") if reopen else None
    statements = list(generator.setup) + [generator.statement() for _ in range(STATEMENTS)]
    breaks = sorted(generator.random.sample(range(len(generator.setup), len(statements)), 3)) if reopen else []
    return evaluate(seed, generator, statements, breaks, journal)


def describe(difference):
    missing = [r for r in difference["expected"] if r not in difference["actual"]]
    extra = [r for r in difference["actual"] if r not in difference["expected"]]
    return (f"-- seed {difference['seed']} statement {difference['position']} ({difference['kind']})\n{difference['statement'][:300]}\n"
            f"   check  : {difference['check'][:120] if difference['check'] != difference['statement'] else 'result'}\n"
            f"   sqlite : {str(missing)[:260]}\n   satsavi: {str(extra)[:260]}")


if __name__ == "__main__":
    first, last = int(sys.argv[1]), int(sys.argv[2])
    with ProcessPoolExecutor(int(os.environ.get("JOBS", "8"))) as pool:
        differences = [d for d in pool.map(compare, range(first, last), chunksize=1) if d]
    os.makedirs(os.path.dirname(RESULTS), exist_ok=True)
    with open(RESULTS, "w") as output: json.dump(differences, output)
    print(f"{last - first} seeds of {STATEMENTS} statements, {len(differences)} stopped at a difference")
    for difference in sorted(differences, key=lambda d: (d["kind"], len(d["statement"])))[:int(os.environ.get("SHOW", "20"))]: print(describe(difference))
    sys.exit(1 if differences else 0)
