"""Read-only benchmark: indexes local disk names, outputs timings and counts only."""
import subprocess, time, json, statistics, sys, pathlib
exe=pathlib.Path(next((arg for arg in sys.argv[1:] if not arg.startswith("--")), "engine/target/release/fluentfind-engine.exe"))
args=[str(exe.absolute())]
if "--snapshot" in sys.argv: args.append("--benchmark-snapshot")
p=subprocess.Popen(args,stdin=subprocess.PIPE,stdout=subprocess.PIPE,encoding="utf-8")
def send(**kw):
    print(json.dumps(kw),file=p.stdin,flush=True)
def receive():
    line=p.stdout.readline()
    if not line: raise RuntimeError("engine stopped")
    m=json.loads(line)
    if m["type"]=="error": raise RuntimeError(m["message"])
    return m
start=time.perf_counter()
try:
    send(cmd="start",roots=[],rebuild=False)
    last=0
    while True:
        m=receive()
        if m["state"]=="ready":break
        if time.perf_counter()-last>10:
            print(m["state"],m["count"],flush=True)
            last=time.perf_counter()
    print("indexed",m["count"],"after",round(time.perf_counter()-start,2),"s, pid",p.pid,flush=True)
    i=0
    cases=[("",0,"name"),("win",0,"name"),("ext:dll",0,"name"),("",1000000,"name"),("win",10000,"name"),("ext:dll",0,"modified")]
    results={c:[] for c in cases}
    for cycle in range(8):
        # Rotate through queries so an exact repeated request cannot use the
        # previous result handle. The disk index stays warm in this benchmark.
        for q,offset,order in cases:
            i+=1
            t=time.perf_counter()
            send(cmd="search",id=i,q=q,kind="all",sort=order,desc=order=="modified",path=False,regex=False,pinyin="--pinyin" in sys.argv,offset=offset,limit=100,**{"case":False})
            while True:
                m=receive()
                if m["type"]=="results" and m["id"]==i: break
            results[(q,offset,order)].append((round(1000*(time.perf_counter()-t),2),m["total"],len(m["items"])))
    for (q,offset,order),measurements in results.items():
        times=[r[0] for r in measurements]
        _,total,n=measurements[-1]
        print(repr(q),offset,order,"found",total,"rows",n,"first_ms",times[0],"median_ms",statistics.median(times),"all_ms",times,flush=True)
finally:
    if p.poll() is None:
        send(cmd="quit")
        p.wait(timeout=10)
