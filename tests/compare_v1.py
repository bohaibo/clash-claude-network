"""Development-only, offline comparison. Run -I -B with the existing local interpreter.
Only extract the named pure merge functions from the pinned Git blob; never import the application.
"""
import ast, base64, copy, json, subprocess, tempfile
from pathlib import Path
import yaml

here = Path(__file__).resolve().parents[1]
local = here / ".local"
revision = "7c99a69bdf232a357d02d8bcaee51021052a7dd4"
source = subprocess.check_output(["git", "-C", str(here.parent / "clash-claude-network"),
    "show", revision + ":scripts/client.py"]).decode("utf-8-sig")
names = {"load","safe_file","restore_yaml","parse_project_wrapper","strip_project_wrapper","client_restore_targets"}
functions = [n for n in ast.parse(source).body if isinstance(n,ast.FunctionDef) and n.name in names]
assert len(functions) == len(names)
def require(ok, message):
    if not ok:
        raise ValueError(message)
scope = dict(yaml_loads=yaml.safe_load, yaml_dumps=yaml.safe_dump, yaml=yaml, copy=copy,
             GROUP="Claude-Overseas-Pinned",json=json,require=require)
exec(compile(ast.Module(body=functions,type_ignores=[]),"<V1 merge>","exec"),scope)

def unpack(folder, files):
    for name, data in files.items():
        p=(folder/name).resolve()
        assert p.is_relative_to(folder.resolve())
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_bytes(base64.b64decode(data))

def value(key,text):
    return yaml.safe_load(text) if key.endswith(".yaml") else text

cases=json.loads((local/"parity.json").read_bytes())
for case in cases:
    with tempfile.TemporaryDirectory(dir=local) as temp:
        root=Path(temp)/"now"
        old=Path(temp)/"before"
        unpack(root,case["now"])
        unpack(old,case["saved"])
        result=case["result"]
        try:
            targets,remove,_=scope["client_restore_targets"](root,old,{},json.loads(case["journal"]))
        except ValueError:
            assert result is None,case["label"]
        else:
            if case["label"]=="manual-duplicate-node":
                assert result is None, "FIX-002: ambiguous node accepted"
                print("FIX-002 confirmed: V1 accepted duplicate nodes, V2 refused")
                continue
            assert result is not None,case["label"]
            writes={p.relative_to(root).as_posix():value(p.name,s) for p,s in targets.items()}
            actual={k:value(k,base64.b64decode(v).decode()) for k,v in result["Writes"].items()}
            assert json.dumps(actual,sort_keys=True)==json.dumps(writes,sort_keys=True),case["label"]
            assert sorted(result["Remove"])==sorted(p.relative_to(root).as_posix() for p in remove),case["label"]
    print("MATCH",case["label"])
print(len(cases),"V1/V2 comparisons passed")
