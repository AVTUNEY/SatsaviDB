"""Shrinks one difference found by compare_writes.py. Usage: shrink_writes.py SEED"""
import json, re, sys
import compare_writes as tool


def same_difference(wanted, statements, breaks, journal):
    found = tool.first_difference(statements, breaks, journal, wanted["undefined"])
    if found is None or found["kind"] != wanted["kind"]: return None
    if found["actual"][:1] and tool.is_error(found["actual"]) != tool.is_error(wanted["actual"]): return None
    if tool.is_error(found["expected"]) != tool.is_error(wanted["expected"]): return None
    return found


def shrink(wanted):
    statements, breaks, journal = wanted["statements"][:wanted["position"] + 1], [b for b in wanted["breaks"] if b <= wanted["position"]], wanted["journal"]
    if same_difference(wanted, statements, [], None): breaks, journal = [], None
    elif same_difference(wanted, statements, breaks, "delete"): journal = "delete"
    size = max(1, len(statements) // 2)
    while size:
        i = 2
        while i < len(statements):
            shorter = statements[:i] + statements[i + size:]
            if any(text.startswith("CREATE TABLE") and "IF NOT" not in text for text in statements[i:i + size]):
                i += 1 if size == 1 else size
                continue
            moved = [b - size if b > i else b for b in breaks]
            if same_difference(wanted, shorter, moved, journal): statements, breaks = shorter, moved
            else: i += size
        size //= 2
    changed = True
    while changed:
        changed = False
        for i, text in enumerate(statements):
            for shorter in variants(text):
                trial = statements[:i] + [shorter] + statements[i + 1:]
                if same_difference(wanted, trial, breaks, journal):
                    statements, changed = trial, True
                    break
            if changed: break
    return statements, breaks, journal


def variants(text):
    insert = re.match(r"(INSERT.* VALUES )(\(.*?\)(?:, \(.*?\))+)(| RETURNING.*| ON CONFLICT.*)$", text)
    if insert:
        rows = re.findall(r"\([^()]*\)", insert.group(2))
        for i in range(len(rows)): yield insert.group(1) + ", ".join(rows[:i] + rows[i + 1:]) + insert.group(3)
    trigger = re.match(r"(CREATE TRIGGER.* BEGIN )(.*)( END)$", text)
    if trigger:
        body = [part + ";" for part in trigger.group(2).split("; ") if part]
        for i in range(len(body)):
            if len(body) > 1: yield trigger.group(1) + " ".join(b.rstrip(";") + ";" for b in body[:i] + body[i + 1:]) + trigger.group(3)
    for pattern in (r" RETURNING .*$", r" WHEN .*? (?=BEGIN)", r" ON (DELETE|UPDATE) (CASCADE|SET NULL|SET DEFAULT|RESTRICT|NO ACTION)", r" DEFERRABLE INITIALLY DEFERRED",
                    r" COLLATE NOCASE", r" AUTOINCREMENT", r", CHECK \([^()]*\)", r", CONSTRAINT small CHECK \([^()]*\)", r", UNIQUE \(a, b\)", r" DEFAULT '?\w+'?", r" DESC"):
        shorter = re.sub(pattern, "" if "WHEN" not in pattern else " ", text, count=1)
        if shorter != text: yield shorter


if __name__ == "__main__":
    with open(tool.RESULTS) as results: wanted = next(d for d in json.load(results) if d["seed"] == int(sys.argv[1]))
    statements, breaks, journal = shrink(wanted)
    found = tool.first_difference(statements, breaks, journal, wanted["undefined"])
    print(f"-- journal {journal}, reopened before {breaks}")
    print(";\n".join(statements) + ";")
    print(tool.describe(dict(found, seed=wanted["seed"])))
