"""Exercise the actual macOS workspace_check pair against a deterministic provider."""
import argparse
from contextlib import contextmanager
import hashlib
import secrets
import http.client
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import threading
from urllib.parse import urlencode

from qualify_metamagic import (api, binary_digest, confirm_callbacks, CONTENT_LIMIT, GUID, installed_host,
                               payload, QualificationError, require, reserve_host_port, write_configuration)

MODEL = "metamagic-check-fixture"
TARGET = "CheckedTests.csproj"
BUILD = {"profile": "dotnet-build", "options": {"configuration": "release"}}
TEST = {"profile": "dotnet-test", "options": {"configuration": "release"}}
CONTROL = {"version": 1, "when": "buildSucceeded", "target": TARGET,
           "action": {"tool": "workspace_check", "arguments": TEST}}
PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup><TargetFramework>net11.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
<ItemGroup>
<PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.8.1" />
<PackageReference Include="xunit" Version="2.9.3" />
<PackageReference Include="xunit.runner.visualstudio" Version="3.1.5" />
</ItemGroup>
</Project>"""
CASES = {
    "pass": "[Fact] public void Required() => Assert.True(true);",
    "build-fail": "public void Broken() => MissingMethod();",
    "fail": "[Fact] public void Required() => Assert.Equal(1, 2);",
    "skip": '[Fact(Skip = "required")] public void Required() => Assert.True(true);',
    "zero": "",
    "stop-build": "",
    "stop-test": """[Fact] public void Required() {
        System.IO.File.WriteAllText(System.IO.Path.Combine(System.Environment.GetEnvironmentVariable("DOTNET_CLI_HOME"), "started"), "started");
        System.Threading.Thread.Sleep(60000);
    }""",
}
CHECK = re.compile(
    rf"Metamagic check \"(?P<profile>dotnet-build|dotnet-test)\" receipt (?P<receipt>{GUID}) "
    rf"run (?P<run>{GUID}) sdk \"(?P<sdk>[\d.]+)\" snapshot \"(?P<snapshot>[a-f0-9]{{64}})\" "
    r"status \"(?P<status>ok|failed)\" exit (?P<exit>-?\d+) tests (?P<total>\d+) "
    r"passed (?P<passed>\d+) failed (?P<failed>\d+) skipped (?P<skipped>\d+) identity \"(?P<identity>[a-f0-9]{64}|none)\"")


def identity(outcome):
    return hashlib.sha256(("CheckedTest.Required|" + outcome).encode()).hexdigest()


def verified(result):
    expected = dict(status="ok", exit=0, total=1, passed=1, failed=0, skipped=0, identity=identity("Passed"))
    return all(type(result.get(k)) is type(v) and result[k] == v for k, v in expected.items())


def transcript_valid(mode, sends):
    return sends == {"build-test": [0, 2], "build-serial": [0, 1, 2]}.get(mode)


@contextmanager
def restored_fixture(root, case):
    # The host never changes flags on user data. Only files created here are sealed.
    sdk = Path("/opt/dotnet/dotnet")
    version = subprocess.check_output([sdk, "--version"], cwd=root, text=True).strip()
    require(re.fullmatch(r"11\.0\.\d+", version), "trustedNet11Required")
    (root / "global.json").write_text(json.dumps({"sdk": {"version": version, "rollForward": "disable"}}))
    project = PROJECT
    if case == "stop-build":
        project = project.replace("</Project>", """
            <UsingTask TaskName="PauseCheck" TaskFactory="RoslynCodeTaskFactory"
                       AssemblyFile="$(MSBuildToolsPath)/Microsoft.Build.Tasks.Core.dll">
              <Task><Code Type="Fragment" Language="cs">
                System.IO.File.WriteAllText(System.IO.Path.Combine(System.Environment.GetEnvironmentVariable("DOTNET_CLI_HOME"), "started"), "started");
                System.Threading.Thread.Sleep(60000);
              </Code></Task>
            </UsingTask>
            <Target Name="BlockFixture" BeforeTargets="BeforeBuild"><PauseCheck /></Target>
            </Project>""")
    (root / TARGET).write_text(project)
    (root / "CheckedTest.cs").write_text("using Xunit; public sealed class CheckedTest {" + CASES[case] + "}")
    restore = subprocess.run([sdk, "restore", TARGET, "--source", str(Path.home() / ".nuget/packages"),
                              "--disable-build-servers", "-p:NuGetAudit=false"],
                             env={"PATH": "/usr/bin:/bin", "HOME": str(Path.home()),
                                  "DOTNET_CLI_HOME": str(root.parent), "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
                                  "NUGET_PACKAGES": str(Path.home() / ".nuget/packages")},
                             cwd=root, timeout=90, capture_output=True)
    require(restore.returncode == 0, "offlineRestore")
    sealed = []
    try:
        for path in sorted(root.rglob("*"), reverse=True) + [root]:
            info = path.lstat()
            require(stat.S_ISDIR(info.st_mode) or (stat.S_ISREG(info.st_mode) and info.st_nlink == 1), "fixtureLink")
            os.chflags(path, info.st_flags | stat.UF_IMMUTABLE, follow_symlinks=False)
            sealed.append((path, info.st_flags))
        yield version
    finally:
        for path, flags in reversed(sealed):
            os.chflags(path, flags, follow_symlinks=False)


class Actor(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_POST(self):
        try:
            size = int(self.headers.get("Content-Length", "0"))
            require(0 < size <= CONTENT_LIMIT and self.path == "/v1/chat/completions", "providerRequest")
            request = json.loads(self.rfile.read(size))
            count = sum(m["role"] == "tool" for m in request["messages"])
            self.server.sends.append(count)
            require(len(self.server.sends) <= 3 and request["model"] == MODEL, "providerSequence")
            schema = next((t["function"]["parameters"] for t in request.get("tools", [])
                           if t["function"]["name"] == "workspace_check"), None)
            require(schema is not None, "workspaceCheckUnavailable")
            guarded = self.server.mode == "build-test"
            require(("metamagic" in schema["properties"]) == guarded, "declaration")
            delta = {"role": "assistant"}
            if count < self.server.expected_calls:
                args = dict(TEST if count else BUILD)
                if guarded and not count:
                    args["metamagic"] = CONTROL
                delta["tool_calls"] = [{"index": 0, "id": "check-" + str(count), "type": "function",
                                        "function": {"name": "workspace_check", "arguments": json.dumps(args)}}]
                finish = "tool_calls"
            else:
                delta["content"] = "Observed."
                finish = "stop"

            def chunk(message, reason):
                return "data: " + json.dumps({"id": "fixture", "created": 1, "object": "chat.completion.chunk",
                    "model": MODEL, "choices": [{"index": 0, "delta": message, "finish_reason": reason}]}) + "\n\n"

            body = (chunk(delta, None) + chunk({}, finish) + "data: [DONE]\n\n").encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
        except QualificationError as error:
            self.server.error = str(error)
            self.send_error(400)


def exercise_stop(base, port, key, request, actor, case):
    # Block the actual MSBuild target or xUnit method, then stop this Work.
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=180)
    try:
        connection.request("POST", "/api/intelligence/ping-stream", body=json.dumps(request),
                           headers={"X-Arcanum-Key": key, "Content-Type": "application/json"})
        response = connection.getresponse()
        work = response.getheader("X-Arcanum-Work-Id")
        require(response.status == 200 and work and re.fullmatch(GUID, work), "workIdentity")
        deadline = time.monotonic() + 120
        while not list(base.glob("arcanum-workspace-check-*/dotnet-cli-home/started")):
            require(time.monotonic() < deadline and actor.error is None and len(actor.sends) <= 1, "processBarrier")
            time.sleep(0.05)
        status, _, _ = api(port, f"/api/intelligence/work/{work}/stop", 30, "POST", key=key)
        require(status == 200, "stop")
        frames = [json.loads(line) for line in response.read(CONTENT_LIMIT).splitlines() if line]
        require([f.get("data") for f in frames if f["type"] == "error"] == ["Hub.InferenceStopped"], "stopOutcome")
        calls = [json.loads(f["toolCall"]["argumentsJson"]) for f in frames if f["type"] == "toolCall"]
        require(actor.sends == [0] and calls == ([BUILD] if case == "stop-build" else [BUILD, TEST]), "stopDispatch")
        deadline = time.monotonic() + 15
        while list(base.glob("arcanum-workspace-check-*")):
            require(time.monotonic() < deadline, "stopCleanup")
            time.sleep(0.05)
    finally:
        connection.close()


def run(args, mode, case, record):
    with tempfile.TemporaryDirectory(prefix="metamagic-check-") as folder, ThreadingHTTPServer(("127.0.0.1", 0), Actor) as actor:
        base = Path(folder).resolve()
        workspace = base / "workspace"
        workspace.mkdir(mode=0o700)
        profile = base / "arcanum-tests/profile/.config/arcanum"
        profile.mkdir(parents=True, mode=0o700)
        port = reserve_host_port()
        write_configuration(profile, actor.server_port, port, MODEL, workspace, 65536, None)
        config = profile / "arcanum.json"
        settings = json.loads(config.read_text())
        host = settings["Arcanum"]
        host["features"].update(workspaceChecks=True, guild=False)
        host.pop("localRuntimes")
        host["providers"][0].pop("localRuntimeId")
        config.write_text(json.dumps(settings))
        actor.mode, actor.sends, actor.error = mode, [], None
        expected = [BUILD] if case == "build-fail" else [BUILD, TEST]
        actor.expected_calls = len(expected)
        record.update(mode=mode, case=case, sends=actor.sends, verified=False)
        thread = threading.Thread(target=actor.serve_forever, daemon=True)
        thread.start()
        try:
            witness, identity_context = secrets.token_bytes(32), {}
            with restored_fixture(workspace, case) as sdk, installed_host(
                    args, base, profile, workspace, port, mode, witness=witness) as (key, meta):
                record.update(sdk=sdk, rid=meta["runtimeIdentifier"], nativeAot=meta["nativeAot"])
                session = payload(port, "/api/sessions", 10, {"title": "Build qualification"}, key)["id"]
                request = {"prompt": "Build CheckedTests.csproj in Release and test the same project after success.",
                           "sessionId": session, "workingDirectory": str(workspace), "model": MODEL,
                           "skipSpellRouting": True, "unattendedMode": True, "parallelToolCalls": False}
                if case.startswith("stop-"):
                    exercise_stop(base, port, key, request, actor, case)
                    record["stoppedAndCleaned"] = True
                    return
                start = time.monotonic()
                status, _, body = api(port, "/api/intelligence/ping-stream", 240, "POST", json.dumps(request).encode(), key, identity=identity_context)
                record["turnMilliseconds"] = round(1000 * (time.monotonic() - start))
                require(actor.error is None, actor.error)
                frames = [json.loads(line) for line in body.splitlines() if line]
                errors = [f.get("data") for f in frames if f["type"] == "error"]
                require(status == 200 and not errors and frames[-1]["type"] == "result", "terminalOutcome")
                calls = [f["toolCall"] for f in frames if f["type"] == "toolCall"]
                require(len(calls) == len(expected) and all(c["name"] == "workspace_check" for c in calls)
                        and [json.loads(c["argumentsJson"]) for c in calls] == expected, "nativeActions")
                require(actor.sends == [0, 1] if case == "build-fail" else transcript_valid(mode, actor.sends), "sendCount")
                query = urlencode({"search": "Metamagic check ", "limit": 8})
                entries = payload(port, f"/api/logs?{query}", 10, key=key)["entries"]
                require(len(entries) == len(expected), "ownerEvidence")
                runs = []
                for entry in entries:
                    match = CHECK.search(entry["message"])
                    require(match, "ownerBinding")
                    observation = match.groupdict()
                    for field in ("exit", "total", "passed", "failed", "skipped"):
                        observation[field] = int(observation[field])
                    runs.append(observation)
                runs.sort(key=lambda r: r["profile"])
                history = payload(port, f"/api/sessions/{session}/entries", 10, key=key)
                pairs = [e for e in reversed(history) if e["toolCallId"] or e["role"].lower() == "system"]
                require(len(pairs) == 2 * len(expected), "sessionPairs")
                result_ids = []
                for check, call in zip(runs, calls):
                    receipt = payload(port, f"/api/sessions/{session}/tool-invocations/{check['receipt']}", 10, key=key)
                    offset = 2 * len(result_ids)
                    invocation, outcome = pairs[offset:offset + 2]
                    require(receipt["state"] == "completed" and receipt["receiptId"] == check["receipt"]
                            and receipt["round"] == len(result_ids) and receipt["call"] == 0
                            and invocation["role"].lower() == "assistant" and invocation["toolName"] == "workspace_check"
                            and invocation["toolCallId"] == call["callId"] and outcome["role"].lower() == "system"
                            and outcome["id"] == receipt["resultEntryId"], "receiptBinding")
                    result_ids.append(receipt["resultEntryId"])
                completed = [f["providerCall"] for f in frames if (f.get("providerCall") or {}).get("phase") == "completed"]
                links, _ = confirm_callbacks(port, key, session, mode, result_ids,
                    witness=witness, work=identity_context["work"], calls=[call["callId"] for call in calls],
                    sends=actor.sends, author=hashlib.sha256(completed[0]["modelCallId"].encode()).hexdigest()
                    if completed else None, optional=case == "build-fail")
                record["omissions"] = len(links)
                require(not list(base.glob("arcanum-workspace-check-*")), "runCleanup")
                if case == "build-fail":
                    build, = runs
                    record.update(build=build)
                    require(build["profile"] == "dotnet-build" and build["sdk"] == sdk and build["exit"] != 0
                            and build["status"] == "failed", "buildFailure")
                    return
                build, test = runs
                record.update(build=build, test=test)
                require(build["profile"] == "dotnet-build" and test["profile"] == "dotnet-test"
                        and build["run"] != test["run"] and build["snapshot"] == test["snapshot"]
                        and build["sdk"] == test["sdk"] == sdk and build["status"] == "ok"
                        and build["exit"] == 0, "buildBinding")
                record["verified"] = verified(test)
                require(record["verified"] == (case == "pass"), "oracle")
                if case == "fail":
                    require(test["failed"] == 1 and test["exit"] != 0 and test["identity"] == identity("Failed"), "failure")
                if case == "zero":
                    require(test["total"] == 0 and test["exit"] == 0, "zero")
                if case == "skip":
                    require(test["skipped"] == 1 and test["identity"] == identity("NotExecuted"), "skip")
        finally:
            actor.shutdown()
            thread.join(5)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--executable", required=True, type=Path)
    args = parser.parse_args()
    report = {"disposition": "inconclusive", "arms": [], "provider": "scripted-loopback"}
    try:
        require(sys.platform == "darwin" and Path("/opt/dotnet/dotnet").is_file(), "macOSNet11Unavailable")
        args.executable = args.executable.resolve()
        report["apphostSha256"] = binary_digest(args.executable)
        for mode, case in [("build-serial", "pass")] + [("build-test", case) for case in CASES]:
            record = {}
            report["arms"].append(record)
            run(args, mode, case, record)
        report["disposition"] = "passed"
    except QualificationError as error:
        report["reason"] = str(error)
    except (OSError, ValueError, KeyError, IndexError, subprocess.SubprocessError) as error:
        report["reason"] = type(error).__name__
    print(json.dumps(report, indent=2))
    return int(report["disposition"] != "passed")


if __name__ == "__main__":
    sys.exit(main())
