"""Shrinks one difference found by compare.py. Usage: shrink.py SEED QUERY_NUMBER"""
import sys,subprocess,re,os
sys.path.insert(0,os.path.dirname(os.path.abspath(__file__)))
import compare as fuzz
def out(cmd,sql):
    try: p=subprocess.run(cmd,input=sql,capture_output=True,text=True,timeout=8)
    except subprocess.TimeoutExpired: return ["T"]
    if re.search("rror",p.stdout+p.stderr): return ["ERR"]
    return sorted(fuzz.norm(l) for l in p.stdout.split("\n") if l)
def differs(sch,q):
    sql="\n".join(sch)+"\n"+q+"\n"; a=out(["sqlite3","-nullvalue","NULL",":memory:"],sql)
    return a!=["ERR"] and a!=out([fuzz.BIN,"--list","--no-header",":memory:"],sql)
def rows(l):
    m=re.match(r"(INSERT INTO \w+ VALUES )(.*);$",l)
    return (m.group(1),re.findall(r"\([^()]*\)",m.group(2))) if m else None
def cuts(q):
    L=[]
    for m in re.finditer(r"\(",q):
        d=0
        for j in range(m.start(),len(q)):
            d+=(q[j]=="(")-(q[j]==")")
            if d==0: break
        inner=q[m.start()+1:j]; dd=0
        for k in range(len(inner)):
            dd+=(inner[k]=="(")-(inner[k]==")")
            if dd==0:
                for op in(" AND "," OR "):
                    if inner.startswith(op,k): L.append(q[:m.start()]+inner[:k]+q[j+1:]); L.append(q[:m.start()]+inner[k+len(op):]+q[j+1:])
    L.append(re.sub(r" WHERE .*?( GROUP| ORDER|;)",r"\1",q)); L.append(re.sub(r" ORDER BY .*;",";",q)); L.append(q.replace("DISTINCT ","",1)); L.append(re.sub(r" LIMIT .*;",";",q)); L.append(re.sub(r" OFFSET \d+","",q))
    for m in re.finditer(r" AND ",q):
        for e in(" JOIN"," LEFT"," CROSS"," WHERE",")"," GROUP"," ORDER",";"):
            j=q.find(e,m.end()); 
            if j>0: L.append(q[:m.start()]+q[j:])
    for m in re.finditer(r", ",q):
        for e in(","," FROM"):
            j=q.find(e,m.end())
            if j>0: L.append(q[:m.start()]+q[j:])
    for m in re.finditer(r"(LEFT JOIN|CROSS JOIN|JOIN) ",q):
        for e in(" LEFT"," CROSS"," JOIN"," WHERE",")",";"," GROUP"," ORDER"):
            j=q.find(e,m.end())
            if j>0: L.append(q[:m.start()].rstrip()+q[j:])
    return [x for x in L if x!=q and len(x)<len(q)]
import json
x=next(d for d in json.load(open(fuzz.RESULTS)) if d[0]==int(sys.argv[1]) and d[1]==int(sys.argv[2])); sch,q=x[4],x[3]
assert differs(sch,q),"the query alone gives the right answer: it depends on earlier statements of the seed"
ch=True
while ch:
    ch=False
    for c in sorted(set(cuts(q)),key=len):
        if differs(sch,c): q=c; ch=True; break
    if ch: continue
    for i,l in enumerate(sch):
        t=sch[:i]+sch[i+1:]
        if differs(t,q): sch=t; ch=True; break
        r=rows(l)
        if r and len(r[1])>1:
            for k in range(len(r[1])):
                t=sch[:i]+[r[0]+", ".join(r[1][:k]+r[1][k+1:])+";"]+sch[i+1:]
                if differs(t,q): sch=t; ch=True; break
        if ch: break
print("\n".join(sch)); print(q); sql="\n".join(sch)+"\n"+q+"\n"
print("  sqlite",out(["sqlite3","-nullvalue","NULL",":memory:"],sql)); print("  now   ",out([fuzz.BIN,"--list","--no-header",":memory:"],sql))
