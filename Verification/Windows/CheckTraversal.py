"""Compare locally timestamped game observations without sending probe data to clients."""
import math
from pathlib import Path
import re
import sys


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def read(path):
    rows = []
    for line in Path(path).read_text(encoding="utf-8-sig").splitlines():
        match = re.match(r"^(\d\d):(\d\d):(\d\d\.\d+) (\w+) (.+)$", line)
        if not match:
            continue
        hh, mm, ss, kind, data = match.groups()
        t = 3600*int(hh)+60*int(mm)+float(ss)
        fields = dict(re.findall(r"(\w+)=([^ ]*)",data))
        require(kind != "ERROR", line)
        rows.append((t, kind, data, fields))
    return rows


def only(rows, kind, prefix=""):
    matches=[row for row in rows if row[1]==kind and row[2].startswith(prefix)]
    require(len(matches)==1, f"Expected one {kind} {prefix}, found {len(matches)}")
    return matches[0]


def elapsed(t, origin):
    return (t-origin+43200)%86400-43200


def close(p, x, y, tolerance=24):
    return math.hypot(float(p["x"])-x,float(p["y"])-y) <= tolerance


server = read(sys.argv[1])
auth = only(server,"AUTH","traversal")[3]
require(auth["authority"]=="True" and int(auth["clients"])==len(sys.argv)-2, "Missing authority or client")
only(server,"DONE","traversal")
gates = only(server,"PFO","round=")[3]
for path in sys.argv[2:]:
    client=read(path)
    screens=[p for _,kind,_,p in client if kind=="CLIENT" and p.get("screen")=="GameScreen"]
    require(screens and all(p["authority"]=="False" and p["peer"]=="True" for p in screens),
            f"{path} missing client or wrong authority")
    for test in ("sensor","unresponsive","platform","pet"):
        start,_,_,initial = only(server,"BEGIN",test+" ")
        finish,_,_,final = only(server,"SETTLED",test+" ")
        result = only(server,"RESULT",test+" ")[3]
        actor = initial["id"]
        label=f"{Path(path).stem} {test} actor={actor}"
        require(result["pass"]=="True" and final["id"]==actor, label+" failed on server")
        duration = elapsed(finish,start)
        samples = [(elapsed(t,start),p) for t,kind,_,p in client if kind=="REMOTE" and p["id"]==actor and
                   0<=elapsed(t,start)<=duration]
        rows=[p for _,p in samples]
        require(len(rows)>=10 and all(p["door"]==gates["door"].split("@")[0] and
                p["hatch"]==gates["hatch"].split("@")[0] for p in rows), label+" missing entity samples")
        end=[p for t,p in samples if duration-t<=0.7]
        distances=[math.hypot(float(p["x"])-float(final["x"]),float(p["y"])-float(final["y"])) for p in end]
        require(len(end)>=3 and max(distances)<=24 and all(p["hull"]==final["hull"] and
                abs(float(p["hp"])-float(final["hp"]))<=1 for p in end),label+f" did not settle: {end[-1:]}")
        require(all(p["climb"]=="False" for p in rows),label+" unexpected climb")
        if test=="sensor":
            require(any(float(p["open"])==0 and float(p["x"])<400 for p in rows) and
                    any(float(p["open"])>.95 and abs(float(p["x"])-512)<50 for p in rows) and
                    float(end[-1]["open"])==0,label+" missing automatic door cycle")
        elif test=="unresponsive":
            require(all(p.get("target")=="Pet" and float(p["open"])==0 and float(p["x"])<512 for p in rows) and
                    result["timeout"]=="True",label+" unexpected crossing or opening")
        elif test=="platform":
            require(any(close(p,-1560,-226,35) and p["floor"]=="True" for p in rows) and
                    any(-435<float(p["y"])<-263 and p["floor"]=="False" and abs(float(p["x"])+1536)<70 for p in rows) and
                    all(p["floor"]=="True" for p in end),
                    label+" missing platform descent")
        else:
            require(all(p["species"].lower()=="mudraptor_pet" for p in rows) and
                    any(p["hull"]==initial["hull"] and float(p["gap"])==0 for p in rows) and
                    any(abs(float(p["x"]))<65 and -135<float(p["y"])<45 and float(p["gap"])>.95
                        and p["floor"]=="False" for p in rows) and final["hull"]!=initial["hull"] and
                    all(p["floor"]=="True" for p in end),label+" missing shaft descent")
            for peer, trace in [("server",server),("client",client)]:
                shaft=[p for t,kind,_,p in trace if kind=="SHAFT" and p["id"]==actor and
                       p["drop"]=="True" and 5<float(p["y"])<45 and 0<=elapsed(t,start)<=duration]
                upright=sum(abs(math.sin(float(p["angle"])))<0.4 for p in shaft)
                require(upright>=3, f"{label} {peer} capsule did not turn before the opening ({upright}/{len(shaft)})")
                print(f"POSTURE {label} {peer} upright={upright}/{len(shaft)}")
        print(f"PASS {label} samples={len(rows)} hull={final['hull']} finalMaxDistance={max(distances):.2f}")
