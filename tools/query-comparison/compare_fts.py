"""Compares full-text search in SatsaviDB and SQLite FTS5 on random documents, changes and queries.

Usage: compare_fts.py FIRST_SEED LAST_SEED
Environment: SATSAVI (console binary), RESULTS (output file), JOBS (processes), STATEMENTS (per seed), SHOW, TIMEOUT.
Every seed creates one FTS5 table, then mixes inserts, updates, deletes, transactions and queries. Queries use terms,
phrases, prefixes, NEAR, boolean operators, column filters and the bm25, highlight and snippet functions.
Queries with NOT, and OR with phrases, NEAR or column filters, are compared without ranking and highlighting: SQLite also
counts phrases of a side that did not match when its scan stands on the same row. Filters that exclude every column are
avoided, because SQLite then ignores other matches of the same row.
Half of the seeds use a file that is closed and reopened. Exit code 1 means at least one difference.
"""
import json, os, random, shutil, sys, tempfile
from concurrent.futures import ProcessPoolExecutor
import compare_writes as tool

RESULTS = os.environ.get("RESULTS", os.path.join(tool.REPO, "artifacts/fts-comparison.json"))
STATEMENTS = int(os.environ.get("STATEMENTS", "60"))
WORDS = ["run", "running", "runs", "Run", "cat", "cats", "catalog", "the", "quick", "Fox", "foxes", "a", "b1", "42",
         "e-mail", "don't", "under_score", "café", "Été", "data", "database", "relational", "happy", "happiness"]


class Generator:
    def __init__(self, seed):
        self.random = random.Random(seed)
        self.columns = ["title", "body", "note"][:self.pick(1, 2, 2, 3)]
        self.in_transaction = False

    def pick(self, *options): return self.random.choice(options)

    def chance(self, probability): return self.random.random() < probability

    def text(self):
        if self.chance(.06): return self.pick("NULL", "''", "42", "1.5")
        words = [self.random.choice(WORDS) for _ in range(self.pick(1, 3, 6, 12, 25))]
        return "'" + "".join(w + self.pick(" ", " ", " ", ", ", ". ", "—", "  ") for w in words).strip().replace("'", "''") + "'"

    def term(self):
        word = self.random.choice([w for w in WORDS if w.isalnum() and w.isascii()])
        kind = self.random.random()
        if kind < .6: return word
        if kind < .75: return word[:max(1, len(word) - self.pick(1, 2))] + self.pick("*", " *")
        if kind < .9: return '"' + " ".join(self.random.choice(WORDS) for _ in range(self.pick(1, 2, 2, 3))) + '"' + self.pick("", "", "*")
        if kind < .95: return f"{word} + {self.random.choice(WORDS[:10])}"
        return "^" + word

    def match(self, depth=0):
        kind = self.random.random()
        if depth < 2 and kind < .4:
            return f"({self.match(depth + 1)}) {self.pick('AND', 'OR', 'NOT')} ({self.match(depth + 1)})"
        if kind < .5: return f"{self.term()} {self.term()}"
        if kind < .58: return f"NEAR({self.term()} {self.term()}{self.pick('', ', 2', ', 0')})"
        if kind < .7:
            names = self.random.sample(self.columns, self.pick(1, min(2, len(self.columns))))
            column = names[0] if len(names) == 1 and self.chance(.6) else "{" + " ".join(names) + "}"
            return f"{self.pick('', '', '- ') if len(names) < len(self.columns) else ''}{column} : {self.term()}"
        return self.term()

    def query(self):
        match = self.match().replace("'", "''")
        shown = self.pick("rowid", "rowid", "rowid, *", "rowid, bm25(f)", "rowid, rank", f"rowid, bm25(f, {self.pick('2.0', '0.5, 3.0', '1')})",
                          f"rowid, highlight(f, {self.random.randrange(len(self.columns))}, '[', ']')",
                          f"rowid, snippet(f, {self.pick(-1, 0)}, '[', ']', '...', {self.pick(1, 4, 10)})", "count(*)")
        ranks = "NOT" not in match and not ("OR" in match and any(text in match for text in ("NEAR", '"', "+", ":")))
        if not ranks: shown = self.pick("rowid", "rowid, *", "count(*)")
        where = self.pick(f"f MATCH '{match}'", f"f MATCH '{match}'", f"{self.columns[0] if ':' not in match else 'f'} MATCH '{match}'", f"f = '{match}'", f"f MATCH '{match}' AND rowid > 3")
        order = "" if shown == "count(*)" else self.pick("", " ORDER BY rowid DESC", *([] if not ranks else [" ORDER BY rank, rowid", " ORDER BY rank, rowid LIMIT 3"]))
        return f"SELECT {shown} FROM f WHERE {where}{order}"

    def statement(self):
        kind = self.random.random()
        rowid = self.random.randint(1, 12)
        if kind < .55: return self.query()
        if kind < .7: return f"INSERT INTO f({', '.join(self.columns)}) VALUES ({', '.join(self.text() for _ in self.columns)})"
        if kind < .75: return f"INSERT{self.pick('', ' OR REPLACE', ' OR IGNORE')} INTO f(rowid, {self.columns[0]}) VALUES ({rowid}, {self.text()})"
        if kind < .83: return f"UPDATE f SET {self.pick(*self.columns)} = {self.text()} WHERE rowid = {rowid}"
        if kind < .9: return f"DELETE FROM f WHERE rowid {self.pick('=', '>')} {rowid}"
        if kind < .92: return "SELECT rowid, * FROM f"
        if kind < .93: return "INSERT INTO f(f) VALUES ('optimize')"
        if self.in_transaction:
            self.in_transaction = False
            return self.pick("COMMIT", "ROLLBACK")
        self.in_transaction = True
        return "BEGIN"

    def setup(self):
        tokenizer = self.pick("", "", ", tokenize = 'porter'", ", tokenize = 'unicode61'", ", tokenize = 'ascii'", ", tokenize = 'porter unicode61'")
        statements = [f"CREATE VIRTUAL TABLE f USING fts5({', '.join(self.columns)}{tokenizer})"]
        for _ in range(self.pick(1, 5, 12)):
            statements.append(f"INSERT INTO f({', '.join(self.columns)}) VALUES ({', '.join(self.text() for _ in self.columns)})")
        return statements


def first_difference(statements, breaks):
    sessions, start = [], 0
    for end in list(breaks) + [len(statements)]:
        sessions.append(statements[start:end])
        start = end
    folder = tempfile.mkdtemp(prefix="fts-")
    try:
        expected = tool.run_sqlite(sessions, os.path.join(folder, "sqlite.db") if breaks else ":memory:")
        actual = tool.run_satsavi(sessions, os.path.join(folder, "satsavi.db") if breaks else ":memory:")
    finally:
        shutil.rmtree(folder, ignore_errors=True)
    for position, (text, wanted, got) in enumerate(zip(statements, expected, actual)):
        if wanted != got and not (tool.is_error(wanted) and tool.is_error(got)):
            return {"position": position, "statement": text, "expected": wanted, "actual": got}
    return None


def compare(seed):
    generator = Generator(seed)
    statements = generator.setup() + [generator.statement() for _ in range(STATEMENTS)]
    breaks = sorted(generator.random.sample(range(2, len(statements)), 2)) if generator.chance(.5) else []
    found = first_difference(statements, breaks)
    if found is None: return None
    size = len(statements)
    statements, breaks = statements[:found["position"] + 1], [b for b in breaks if b <= found["position"]]
    if first_difference(statements, []): breaks = []
    i = 1
    while not breaks and i < len(statements) - 1:
        shorter = statements[:i] + statements[i + 1:]
        if first_difference(shorter, []): statements = shorter
        else: i += 1
    return dict(first_difference(statements, breaks) or found, seed=seed, statements=statements, breaks=breaks, size=size)


if __name__ == "__main__":
    first, last = int(sys.argv[1]), int(sys.argv[2])
    with ProcessPoolExecutor(int(os.environ.get("JOBS", "8"))) as pool:
        differences = [d for d in pool.map(compare, range(first, last)) if d]
    os.makedirs(os.path.dirname(RESULTS), exist_ok=True)
    with open(RESULTS, "w") as output: json.dump(differences, output)
    print(f"{last - first} seeds of {STATEMENTS} statements, {len(differences)} stopped at a difference")
    for d in sorted(differences, key=lambda d: sum(map(len, d["statements"])))[:int(os.environ.get("SHOW", "15"))]:
        print(f"-- seed {d['seed']}" + (f" reopened before {d['breaks']}" if d["breaks"] else ""))
        print(";\n".join(d["statements"][-6:])[:700])
        print(f"   sqlite : {str(d['expected'])[:240]}\n   satsavi: {str(d['actual'])[:240]}")
    sys.exit(1 if differences else 0)
