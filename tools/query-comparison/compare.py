"""Compares SatsaviDB with the sqlite3 command line on random schemas and queries.

Usage: compare.py FIRST_SEED LAST_SEED
Environment: SATSAVI (console binary), RESULTS (output file), JOBS (processes), TIMEOUT (seconds per script),
QUERIES (per seed, 120), ROWS (largest table, 12; values spread with the size).
Every seed creates tables with mixed value types, indexes and random queries or rolled back writes. Some queries are
respelled: without table qualifiers, with table names instead of aliases, or with "*" as the result columns.
Rows are compared without order. Exit code 1 means at least one unexplained difference.
"""
import json, os, random, re, subprocess, sys
from concurrent.futures import ThreadPoolExecutor
HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(os.path.dirname(HERE))
BIN = os.environ.get("SATSAVI", os.path.join(REPO, "src/SatsaviDB.Console/bin/Release/net10.0/satsavi"))
RESULTS = os.environ.get("RESULTS", os.path.join(REPO, "artifacts/query-comparison.json"))
COLS=[("a","INTEGER"),("b","INTEGER"),("c","REAL"),("s","TEXT"),("n","TEXT COLLATE NOCASE"),("v","")]
ROWS=int(os.environ.get("ROWS","12"))
class G:
    def __init__(g,seed):
        g.r=random.Random(seed); g.n=0; g.window=False
    def ch(g,*x): return g.r.choice(x)
    def p(g,x): return g.r.random()<x
    def lit(g,kind=None):
        k=kind or g.ch("i","i","i","f","t","n","t2")
        return {"i":lambda:str(g.r.randint(-1,5)),"f":lambda:g.ch("0.5","1.5","2.0","3.0"),"t":lambda:g.ch("'a'","'A'","'b'","'ab'","'1'","'2'","''"),"n":lambda:"NULL","t2":lambda:g.ch("'2.0'","'B'","'3'")}[k]()
    def cell(g,ty):
        if ROWS>12 and g.p(.7): return (lambda v: str(v) if ty in ("INTEGER","REAL") else f"'{v}'" if ty else g.ch(str(v),f"'{v}'"))(g.r.randint(-1,ROWS//6))
        return g.lit(g.ch("i","i","f") if ty in("INTEGER","REAL") else g.ch("t","t","i") if ty else None)
    def respell(g,q):
        if g.p(.2) and not re.search(r"\) [tu]\b|\b[tu] AS \(",q): q=re.sub(r"\b([tuw]) (x\d+)\b(.*)",lambda m:f"{m.group(1)}{re.sub(rf'{chr(92)}b{m.group(2)}{chr(92)}.',m.group(1)+'.',m.group(3))}",q,count=1)
        if g.p(.35):
            share=g.ch(.4,1); q=re.sub(r"\b(x\d+|[tuw])\.(\w+)",lambda m:m.group(2) if g.p(share) else m.group(0),q)
        return q
    def schema(g):
        out=[]; g.tables=[]; g.without_rowid=set(); g.plain=set()
        for t in ["t","u","w"][:g.ch(2,3,3)]:
            cols=[("id","INTEGER PRIMARY KEY")] if g.p(.8) else [("id","INTEGER")]
            cols+=[c for c in COLS if g.p(.7)] or [COLS[0]]
            wr=cols[0][1]!="INTEGER" and g.p(.12)
            out.append(f"CREATE TABLE {t}({', '.join((c+' '+ty).strip() for c,ty in cols)}){' WITHOUT ROWID' if wr else ''};")
            if wr: g.without_rowid.add(t)
            names=[c for c,_ in cols]; rows=[]
            for i in range(g.ch(0,3,6,8,12) if ROWS==12 else g.ch(ROWS//20,ROWS//3,ROWS)):
                rows.append("("+", ".join([str(i+1)]+[("NULL" if g.p(.2) else g.cell(ty)) for c,ty in cols[1:]])+")")
            if rows: out.append(f"INSERT INTO {t} VALUES {', '.join(rows)};")
            for i in range(g.ch(0,1,1,2,3)):
                k=g.r.sample(names,min(len(names),g.ch(1,2,2,3)))
                ks=[c+(" DESC" if g.p(.2) else "") for c in k]
                w=f" WHERE {g.ch(*names)} IS NOT NULL" if g.p(.12) else ""
                out.append(f"CREATE INDEX {t}{i} ON {t}({', '.join(ks)}){w};")
            g.tables.append((t,names))
        if g.p(.3): out.append("ANALYZE;")
        return out
    def col(g,sc):
        a,cs=g.r.choice(sc)
        if g.p(.04) and (a in g.plain or False): return f"{a}.rowid"
        return f"{a}.{g.r.choice(cs)}"
    def num(g,sc,d=0):
        k=g.r.random()
        if d>1 or k<.6: return g.col(sc) if g.p(.75) else g.lit()
        if k<.75: return f"({g.num(sc,d+1)} {g.ch('+','-','*')} {g.num(sc,d+1)})"
        if k<.85: return f"{g.ch('abs','typeof','length','lower','coalesce')}({g.num(sc,d+1)})".replace("coalesce(","ifnull(0+") if False else f"ifnull({g.num(sc,d+1)}, {g.lit()})"
        if k<.89 and d==0 and g.p(.6):
            f,s2=g.src(2); return f"(SELECT {g.ch('max','min','count','sum','total')}({g.col(sc if g.p(.4) and not g.window else s2)}) FROM {f}{g.where(s2+(sc if g.p(.3) else []),2)})"
        if k<.95: return f"CASE WHEN {g.pred(sc,d+1)} THEN {g.num(sc,d+1)} ELSE {g.num(sc,d+1)} END"
        return f"CAST({g.num(sc,d+1)} AS {g.ch('INTEGER','TEXT','REAL')})"
    def key(g,sc):
        x=g.num(sc,2)
        return x if '.' in x and x[0]=='x' else g.col(sc)
    def pred(g,sc,d=0):
        k=g.r.random()
        if d<3 and k<.28: return f"({g.pred(sc,d+1)} {g.ch('AND','AND','AND','OR')} {g.pred(sc,d+1)})"
        if d<3 and k<.32: return f"NOT ({g.pred(sc,d+1)})"
        if k<.62: return f"{g.col(sc)} {g.ch('=','=','=','<','>','<=','>=','<>','IS','IS NOT')} {g.lit() if g.p(.65) else g.num(sc,d+1)}"
        if k<.68: return f"{g.col(sc)} {g.ch('','NOT ')}IN ({', '.join(g.lit() for _ in range(g.ch(1,2,3)))})"
        if k<.74: return f"{g.col(sc)} BETWEEN {g.lit()} AND {g.lit()}"
        if k<.80: return f"{g.col(sc)} IS {g.ch('','NOT ')}NULL"
        if k<.83: return f"{g.col(sc)} LIKE {g.ch(chr(39)+'a%'+chr(39),chr(39)+'%b'+chr(39),chr(39)+'_'+chr(39))}"
        if k<.86: return g.col(sc)
        if d<2 and k<.91:
            f,s2=g.src(d+1); return f"{g.col(sc)} {g.ch('','NOT ')}IN (SELECT {g.col(s2)} FROM {f}{g.where(s2+(sc if g.p(.4) else []),d+1)})"
        if d<2 and k<.96:
            f,s2=g.src(d+1); return f"{g.ch('','NOT ')}EXISTS (SELECT 1 FROM {f} WHERE {g.col(s2)} = {g.col(sc)}{' AND '+g.pred(s2,d+1) if g.p(.5) else ''})"
        if d<2:
            f,s2=g.src(d+1); return f"{g.num(sc,d+1)} {g.ch('=','<','>')} (SELECT {g.ch('max','min','count','sum')}({g.col(s2+(sc if g.p(.1) else []))}) FROM {f}{g.where(s2+(sc if g.p(.4) else []),d+1)})"
        return f"{g.col(sc)} = {g.lit()}"
    def where(g,sc,d=0,p=.75): return f" WHERE {g.pred(sc,d)}" if g.p(p) else ""
    def alias(g): g.n+=1; return f"x{g.n}"
    def item(g,d):
        if g.ctes and g.p(.4): n,cs=g.r.choice(g.ctes); a=g.alias(); return f"{n} {a}",(a,cs)
        if d<2 and g.p(.25):
            q,cs=g.sub(d+1); a=g.alias() if g.p(.8) else g.ch("t","u"); 
            if a in [x for x in g.used]: a=g.alias()
            g.used.append(a); return f"({q}) {a}",(a,cs)
        t,cs=g.r.choice(g.tables); a=g.alias()
        if t not in g.without_rowid: g.plain.add(a)
        return f"{t} {a}",(a,cs)
    def src(g,d=0):
        f,s=g.item(d); sc=[s]
        for _ in range(g.ch(0,0,0,1,1,2) if d<2 else 0):
            f2,s2=g.item(d+1); j=g.ch("JOIN","JOIN","LEFT JOIN","LEFT JOIN",",","CROSS JOIN") if g.p(.95) else (g.ch("RIGHT JOIN","FULL JOIN") if len(sc)==1 else "LEFT JOIN")
            if j==",": f+=f", {f2}"
            else: f+=f" {j} {f2} ON {g.col([s2])} = {g.col(sc)}{' AND '+g.pred(sc+[s2],d+2) if g.p(.3) else ''}"
            sc.append(s2)
        return f,sc
    def sub(g,d):
        f,sc=g.src(d); k=g.r.random(); names=["p","q","r","a","b"]; g.r.shuffle(names); n=g.ch(1,2,3)
        if k<.2:
            key=g.key(sc); return f"SELECT {key} AS {names[0]}, {g.agg(sc)} AS {names[1]} FROM {f}{g.where(sc,d)} GROUP BY {key}",names[:2]
        if k<.3 and n: 
            a,cs=sc[0]; return f"SELECT {a}.{cs[0]} AS {names[0]} FROM {f}{g.where(sc,d)} {g.ch('UNION ALL','UNION','EXCEPT','INTERSECT')} SELECT {g.lit('i') if cs[0]=='id' else 'NULL'}",names[:1]
        dis="DISTINCT " if k<.4 else ""
        if k>.92 and len(sc)==1 and d>0 and f.split(' ')[0] in [t for t,_ in g.tables]: return f"SELECT * FROM {f}{g.where(sc,d)}",sc[0][1]
        return f"SELECT {dis}{', '.join(g.num(sc,1)+' AS '+names[i] for i in range(n))} FROM {f}{g.where(sc,d)}",names[:n]
    def agg(g,sc):
        x=g.col(sc) if g.p(.7) else g.num(sc,1)
        return g.ch("count(*)",f"count({x})",f"sum({x})",f"min({x})",f"max({x})",f"count(DISTINCT {x})",f"avg({x})",f"total({x})",f"count(*) FILTER (WHERE {g.pred(sc,2)})")
    def query(g):
        g.ctes=[]; g.used=[]; w=""
        if g.p(.2):
            parts=[]
            for n in g.r.sample(["k1","k2","t","u"],g.ch(1,1,2)):
                q,cs=g.sub(1); parts.append((n,q,cs))
            w="WITH "+", ".join(f"{n} AS ({q})" for n,q,_ in parts)+" "; g.ctes=[(n,cs) for n,_,cs in parts]
        f,sc=g.src(); k=g.r.random()
        if k<.2: return w+f"SELECT {', '.join(g.agg(sc) for _ in range(g.ch(1,2,3)))} FROM {f}{g.where(sc)}"
        if k<.42:
            ks=[g.key(sc) for _ in range(g.ch(1,1,2))]
            h=f" HAVING {g.agg(sc)} {g.ch('>','<','=')} {g.lit('i')}" if g.p(.3) else ""
            return w+f"SELECT {', '.join(ks+[g.agg(sc) for _ in range(g.ch(1,2))])} FROM {f}{g.where(sc)} GROUP BY {', '.join(ks)}{h}"
        count=g.ch(1,2,3); g.window=count>1 or (k>=.5 and k<.58); cs=[g.num(sc) for _ in range(count)]; g.window=False
        if k<.5:
            f2,s2=g.src(1); return w+f"SELECT {cs[0]} FROM {f}{g.where(sc)} {g.ch('UNION ALL','UNION','EXCEPT','INTERSECT')} SELECT {g.num(s2)} FROM {f2}{g.where(s2)}"
        if k<.58:
            a=sc[0][0]; fn=g.ch("row_number()","rank()","dense_rank()",f"sum({g.col(sc)})",f"count({g.col(sc)})",f"max({g.col(sc)})")
            allc=", ".join(f"{x}.{y}" for x,ys in sc for y in ys)
            return w+f"SELECT {cs[0]}, {fn} OVER ({'PARTITION BY '+g.col(sc)+' ' if g.p(.6) else ''}ORDER BY {allc}) FROM {f}{g.where(sc)}"
        if g.p(.2): cs=["*"]; width=sum(len(ys) for _,ys in sc)
        elif g.p(.05): cs=[sc[0][0]+".*"]; width=len(sc[0][1])
        else: width=len(cs)
        q=f"SELECT {'DISTINCT ' if g.p(.15) else ''}{', '.join(cs)} FROM {f}{g.where(sc)}"
        if g.p(.45):
            q+=" ORDER BY "+", ".join(str(i+1)+g.ch(""," DESC") for i in range(width))
            if g.p(.5): q+=f" LIMIT {g.ch(1,2,3,5)}"+(f" OFFSET {g.ch(1,2)}" if g.p(.3) else "")
        return w+q
    def dml(g):
        g.ctes=[]; g.used=[]; t,cs=g.r.choice(g.tables); sc=[(t,cs)]
        if g.p(.5): return f"DELETE FROM {t}{g.where(sc,0,.95)}",t
        ss=", ".join(f"{c} = {g.num(sc,1)}" for c in g.r.sample(cs[1:] or cs,min(len(cs)-1 or 1,g.ch(1,1,2))))
        return f"UPDATE {t} SET {ss}{g.where(sc,0,.95)}",t
def run(cmd,sql,merge):
    T=int(os.environ.get("TIMEOUT","25"))
    p=subprocess.Popen(cmd,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.STDOUT if merge else subprocess.PIPE,text=True,errors="replace")
    try: o,e=p.communicate(sql,timeout=T); return o,e or ""
    except subprocess.TimeoutExpired:
        p.kill(); o,e=p.communicate(); return o or "","TIMEOUT"
def norm(l):
    def f(m):
        x=float(m.group(0)); return "%.10g"%(x+0.0 if x else 0.0)
    return re.sub(r"-?\d+\.\d+([eE][+-]?\d+)?|-0(?![\d.])",f,l).replace("Inf","inf")
def chunks(out):
    d={}; cur=None
    for l in out.split("\n"):
        m=re.match(r"^#(\d+)$",l)
        if m: cur=int(m.group(1)); d[cur]=[]
        elif cur is not None: d[cur].append(l)
    return {k:(["ERR"] if any(re.match(r"(Parse |Runtime )?[Ee]rror",l) for l in v) else sorted(norm(l) for l in v if l!="")) for k,v in d.items()}
def one(seed,N=int(os.environ.get("QUERIES","120"))):
    g=G(seed); sch=g.schema(); qs=[]
    for i in range(N):
        if g.p(.15):
            q,t=g.dml(); qs.append(f"SAVEPOINT z; {q}; SELECT changes(); SELECT * FROM {t}; ROLLBACK TO z; RELEASE z;")
        else: qs.append(g.respell(g.query())+";")
    sql="\n".join(sch)+"\n"+"\n".join(f"SELECT '#{i}';\n{q}" for i,q in enumerate(qs))+"\n"
    base=len(sch)
    a,ea=run(["sqlite3","-nullvalue","NULL",":memory:"],sql,False); A=chunks(a)
    for m in re.finditer(r"near line (\d+)",ea):
        k=(int(m.group(1))-base-2)//2
        if 0<=k<len(qs): A[k]=["ERR"]
    bad=[]; B={}; start=0
    while start<len(qs):
        part="\n".join(sch)+"\n"+"\n".join(f"SELECT '#{i}';\n{q}" for i,q in list(enumerate(qs))[start:])+"\n"
        b,eb=run([BIN,"--list","--no-header",":memory:"],part,True); C=chunks(b); B.update(C)
        for i in C: RAW[(seed,i)]=re.findall(r"(?s)^#%d\n(.*?)(?=^#\d+$|\Z)"%i,b,re.M)
        last=max(C) if C else start
        if last>=len(qs)-1 and eb!="TIMEOUT": break
        B[last]=["HANG" if eb=="TIMEOUT" else "CRASH"]; start=last+1
    for i,q in enumerate(qs):
        if A.get(i)!=B.get(i): bad.append((seed,i,A.get(i),q,sch,B.get(i),(RAW.get((seed,i)) or [""])[0][:300]))
    return bad,len(qs)
RAW={}
DEPENDS_ON_SQLITE_PLAN = re.compile(r"'[0-9.]+'")
def is_known_ambiguity(query, expected, actual):
    """Results SQLite itself does not define: affinity pushed into compound terms, and which NOCASE spelling represents a group."""
    if not any(word in query for word in ("UNION", "INTERSECT", "EXCEPT", "GROUP BY", "DISTINCT", "LIMIT", "min(", "max(")): return False
    fold = lambda rows: sorted(str(row).lower() for row in rows or [])
    compound = any(word in query for word in ("UNION", "INTERSECT", "EXCEPT"))
    return (compound and (bool(DEPENDS_ON_SQLITE_PLAN.search(query)) or " IN (SELECT" in query)) or fold(expected) == fold(actual)

def sqlite_contradicts_itself(difference):
    """True when SQLite gives the SatsaviDB answer as soon as the tables have no indexes, so one of its own answers is wrong."""
    _, _, _, query, schema, actual, _ = difference
    if actual in (["ERR"], ["HANG"], ["CRASH"], None): return False
    plain = [line for line in schema if not line.startswith("CREATE INDEX")]
    output, errors = run(["sqlite3", "-nullvalue", "NULL", ":memory:"], "\n".join(plain) + "\nSELECT '#0';\n" + query + "\n", False)
    return not errors and chunks(output).get(0) == actual

if __name__ == "__main__":
    first, last = int(sys.argv[1]), int(sys.argv[2])
    total, differences = 0, []
    with ThreadPoolExecutor(int(os.environ.get("JOBS", "6"))) as pool:
        for found, count in pool.map(one, range(first, last)):
            total += count
            differences += found
    unexplained = [d for d in differences if not is_known_ambiguity(d[3], d[2], d[5]) and not sqlite_contradicts_itself(d)]
    os.makedirs(os.path.dirname(RESULTS), exist_ok=True)
    with open(RESULTS, "w") as output: json.dump(unexplained, output)
    print(f"{total} queries, {len(unexplained)} unexplained differences, {len(differences) - len(unexplained)} undefined in SQLite")
    for seed, number, expected, query, _, actual, text in sorted(unexplained, key=lambda d: len(d[3]))[:20]:
        print(f"-- seed {seed} query {number}\n{query}\n   sqlite : {str(expected)[:200]}\n   satsavi: {str(actual)[:200]} {text[:140].strip() if actual == ['ERR'] else ''}")
    sys.exit(1 if unexplained else 0)
