# BackupLabs.exe --mcp end to end, on its own data folder in %TEMP%: python tests\mcp_check.py bin\Release\net10.0-windows\BackupLabs.exe
# run_backup starts a test copy of the app in the tray; this script stops it at the end.
import json, os, subprocess, sys, shutil, tempfile, time

exe = sys.argv[1]
base = os.path.join(tempfile.gettempdir(), "backuplabs-mcp-check")
shutil.rmtree(base, ignore_errors=True)
src, dest = os.path.join(base, "src"), os.path.join(base, "dest")
data = os.path.join(base, "root", "ProtagonistLabs", "Backup Labs")
for d in (src, dest, data): os.makedirs(d)
with open(os.path.join(src, "report-2026.txt"), "w") as f: f.write("hello")
with open(os.path.join(src, "notes.md"), "w") as f: f.write("x")
job = {"Id": "abc123", "Name": "Test docs", "Sources": [src], "Destination": dest, "IntervalHours": 0, "Keep": 5, "SmartKeep": False}
with open(os.path.join(data, "settings.json"), "w") as f:
    json.dump({"Jobs": [job], "LastSeenVersion": "1.7.0", "TimedSchedules": True, "ShelfArtKept": True}, f)

def pids():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq BackupLabs.exe", "/FO", "CSV", "/NH"], capture_output=True, text=True).stdout
    return {int(l.split('","')[1]) for l in out.splitlines() if l.startswith('"BackupLabs.exe"')}
before = pids()
env = dict(os.environ, BACKUPLABS_TEST_ROOT=os.path.join(base, "root"))
p = subprocess.Popen([exe, "--mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, env=env)
n = 0
def rpc(method, params=None):
    global n; n += 1
    p.stdin.write((json.dumps({"jsonrpc": "2.0", "id": n, "method": method, "params": params or {}}) + "\n").encode()); p.stdin.flush()
    return json.loads(p.stdout.readline())
def call(tool, **a):
    r = rpc("tools/call", {"name": tool, "arguments": a})["result"]
    return r["isError"], r["content"][0]["text"]

checks = []
def check(ok, what): checks.append(ok); print(("ok   " if ok else "FAIL ") + what)

init = rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "1"}})
check(init["result"]["serverInfo"]["name"] == "backup-labs", "initialize: " + json.dumps(init["result"]["serverInfo"]))
p.stdin.write(b'{"jsonrpc":"2.0","method":"notifications/initialized"}\n'); p.stdin.flush()
tools = [t["name"] for t in rpc("tools/list")["result"]["tools"]]
check(tools == ["list_jobs", "list_backups", "find_file", "run_backup", "verify_backup"], "tools/list: " + ", ".join(tools))
err, t = call("list_jobs"); jobs = json.loads(t)
check(not err and jobs[0]["name"] == "Test docs" and jobs[0]["schedule"] == "manual" and jobs[0]["keep"] == "the last 5", "list_jobs: " + t[:160])
err, t = call("list_backups", job="Test docs"); check(err and "no backup" in t, "list_backups before any backup: " + t)
err, t = call("run_backup", job="nope"); check(err and "Test docs" in t, "unknown job: " + t)
t0 = time.time(); err, t = call("run_backup", job="test DOCS")
check(not err and "started" in t and "Failed" not in t, f"run_backup ({time.time()-t0:.0f} s): " + t.replace("\n", " | "))
err, t = call("list_backups", job="abc123"); check(not err and len(t.splitlines()) == 1, "list_backups: " + t)
err, t = call("find_file", job="Test docs", query="report"); found = json.loads(t)
check(not err and len(found) == 1 and found[0]["path"].endswith("report-2026.txt") and found[0]["size"] == 5, "find_file: " + t)
err, t = call("find_file", job="Test docs", query="zzz"); check(not err and "No file" in t, "find_file, nothing: " + t)
err, t = call("verify_backup", job="Test docs"); check(not err and "whole" in t, "verify_backup: " + t)
check(rpc("bogus").get("error", {}).get("code") == -32601, "unknown method -> -32601")
p.stdin.close(); p.wait(10)
check(p.returncode == 0, "exits when stdin closes")
for pid in pids() - before: subprocess.run(["taskkill", "/F", "/PID", str(pid)], capture_output=True)  # the tray copy run_backup started, by PID
print("ALL OK" if all(checks) else "SOME FAILED")
sys.exit(0 if all(checks) else 1)
