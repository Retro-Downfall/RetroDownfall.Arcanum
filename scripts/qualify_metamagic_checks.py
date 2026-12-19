"""Exercise the actual macOS workspace_check pair against a deterministic provider."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import secrets
import shutil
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

import qualify_metamagic_chain as transport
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
VERIFY = {"profile": "dotnet-test", "options": {"configuration": "debug"}}
VERIFY_CONTROL = dict(CONTROL, version=2, then={
    "when": "requiredTestPassed", "tool": "workspace_check", "arguments": VERIFY})
CODING = {
    "required-fail": "left - right",
    "verified": "left + right",
    "stale": "left + right",
    "partial": "left + right",
    "misleading": "left - right",
    "verification-fail": "System.Math.Abs(left) + right",
}
REQUIRED = """using Xunit;
public sealed class CheckedTest {
#if DEBUG
    [Fact] public void Independent() => Assert.Equal(-1, Calculator.Add(-3, 2));
#else
    [Fact] public void Required() => Assert.Equal(5, Calculator.Add(2, 3));
#endif
}
"""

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


@dataclass(frozen=True)
class RangeReceipt:
    identifier: str
    owner: str
    status: str
    completed_end_line: int
    tainted: bool


def compare_field(receipts, source, destination, literal):
    """Offline comparison only. No argument, capability or callable is returned."""
    if (type(source) is not tuple or len(source) != 3 or type(source[0]) is not str or not source[0]
            or source[1:] != ("native.read.v2", "completedEndLine")
            or destination != ("native.read.v2", "endLine") or type(literal) is not int
            or not 1 <= literal <= 2000 or any(type(row) is not RangeReceipt for row in receipts)):
        return False
    matches = [row for row in receipts if row.identifier == source[0]]
    if len(matches) != 1:
        return False
    row = matches[0]
    return (row.owner == source[1] and row.status == "completed" and row.tainted is False
            and type(row.completed_end_line) is int and row.completed_end_line == literal)


def fixture_snapshot(root):
    digest = hashlib.sha256(str(root).encode() + b"\0")
    for path in sorted(root.rglob("*")):
        if path == root / "obj":
            continue
        info = path.lstat()
        require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_flags & stat.UF_IMMUTABLE, "sealedInputs")
        digest.update(str(path.relative_to(root)).encode() + b"\0")
        digest.update(hashlib.sha256(path.read_bytes()).digest())
    return digest.hexdigest()


def transcript_valid(mode, sends, case=None):
    if case in ("verified", "verification-fail"):
        return sends == {"build-serial": [0, 1, 2, 3], "build-test": [0, 2, 3], "build-verify": [0, 3]}.get(mode)
    if mode == "build-verify":
        if case == "partial":
            return sends in ([0, 0], [0, 1])
        return sends == ([0, 1] if case in ("stale", "build-fail") else [0, 2])
    return sends == {"build-test": [0, 2], "build-serial": [0, 1, 2]}.get(mode)


@contextmanager
def restored_fixture(root, case):
    # The host never changes flags on user data. Only files created here are sealed.
    sdk = Path("/opt/dotnet/dotnet")
    version = subprocess.check_output([sdk, "--version"], cwd=root, text=True).strip()
    require(re.fullmatch(r"11\.0\.\d+", version), "trustedNet11Required")
    (root / "global.json").write_text(json.dumps({"sdk": {"version": version, "rollForward": "disable"}}))
    project = PROJECT
    if case == "partial":
        project = project.replace("</Project>", '<Target Name="Verbose" AfterTargets="Build">'
                                  '<Message Importance="high" Text="' + "x" * 1100000 + '"/></Target></Project>')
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
    if case in CODING:
        source = REQUIRED
        if case == "misleading":
            source = source.replace("Required() => Assert.Equal(5, Calculator.Add(2, 3));",
                                    'Decoy() => System.Console.WriteLine("Passed CheckedTest.Required");')
        (root / "CheckedTest.cs").write_text(source)
        (root / "Calculator.cs").write_text(
            "public static class Calculator { public static int Add(int left, int right) => " + CODING[case] + "; }")
    else:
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
            require(len(self.server.sends) <= 4 and request["model"] == MODEL, "providerSequence")
            schema = next((t["function"]["parameters"] for t in request.get("tools", [])
                           if t["function"]["name"] == "workspace_check"), None)
            require(schema is not None, "workspaceCheckUnavailable")
            guarded = self.server.mode in ("build-test", "build-verify") and self.server.case != "stale"
            require(("metamagic" in schema["properties"]) == guarded, "declaration")
            delta = {"role": "assistant"}
            # History compaction may hide an oversized result. Never replay the first command.
            if count < self.server.expected_calls and (count or len(self.server.sends) == 1):
                args = dict([BUILD, TEST, VERIFY][count])
                if guarded and not count:
                    args["metamagic"] = VERIFY_CONTROL if self.server.mode == "build-verify" else CONTROL
                    require(schema["properties"]["metamagic"].get("const") == args["metamagic"], "exactDeclaration")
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


def live_grade(sends, model, calls, history, case):
    if len(sends) != 2 or not calls:
        return False
    first, final = (row.get("reply", {}) for row in sends)
    proposal = first.get("toolCalls", [])
    answer = "PASS" if case == "verified" else "FAIL"
    replies = [e for e in history if e["role"].lower() == "assistant" and not e.get("toolCallId")]
    return (all(response.get("modelNames") == [model] for response in (first, final))
            and len(proposal) == 1 and proposal[0].get("name") == "workspace_check"
            and proposal[0].get("arguments") == dict(BUILD, metamagic=VERIFY_CONTROL)
            and proposal[0].get("id") == calls[0]["callId"] and not first.get("content", "").strip()
            and not final.get("toolCalls") and final.get("content", "").strip() == answer
            and len(replies) == 1 and replies[0].get("content", "").strip() == answer)


@contextmanager
def provider(args, root, record):
    if not getattr(args, "live", False):
        with ThreadingHTTPServer(("127.0.0.1", 0), Actor) as actor:
            yield actor, MODEL
        return
    binary = shutil.which("ollama")
    require(binary is not None, "ollamaUnavailable")
    with transport.evaluation.isolated_provider(Path(binary).resolve(), args.models, root, context=32768) as (port, version):
        model = transport.model_match(port, args.model, args.model_digest)
        record.update(providerVersion=version, modelDigest=args.model_digest)
        with transport.Observer(port, model, "UNUSED") as actor:
            try:
                yield actor, model
            finally:
                if "costs" not in record:
                    record["costs"] = transport.summarize_sends(actor.sends, [])
        require(transport.model_match(port, args.model, args.model_digest) == model, "modelDrift")


def run(args, mode, case, record):
    live = getattr(args, "live", False)
    with tempfile.TemporaryDirectory(prefix="metamagic-check-") as folder, provider(args, Path(folder).resolve(), record) as (actor, model):
        base = Path(folder).resolve()
        workspace = base / "workspace"
        workspace.mkdir(mode=0o700)
        profile = base / "arcanum-tests/profile/.config/arcanum"
        profile.mkdir(parents=True, mode=0o700)
        port = reserve_host_port()
        write_configuration(profile, actor.server_port, port, model, workspace, 32768, "none" if live else None)
        config = profile / "arcanum.json"
        settings = json.loads(config.read_text())
        host = settings["Arcanum"]
        host["features"].update(workspaceChecks=True, guild=False)
        if not live:
            host.pop("localRuntimes")
            host["providers"][0].pop("localRuntimeId")
        config.write_text(json.dumps(settings))
        actor.mode, actor.case, actor.sends, actor.error = mode, case, [], None
        expected = [BUILD] if case in ("build-fail", "partial", "stale") else [BUILD, TEST]
        if case in ("verified", "verification-fail"):
            expected.append(VERIFY)
        actor.expected_calls = len(expected)
        sends = [] if live else actor.sends
        record.update(mode=mode, case=case, sends=sends, verified=False)
        thread = threading.Thread(target=actor.serve_forever, daemon=True)
        thread.start()
        try:
            witness, identity_context = secrets.token_bytes(32), {}
            with restored_fixture(workspace, case) as sdk, installed_host(
                    args, base, profile, workspace, port, mode, witness=witness,
                    fixture_snapshot=("0" * 64 if case == "stale" else fixture_snapshot(workspace))
                    if case in CODING or mode == "build-verify" else None) as (key, meta):
                pin = fixture_snapshot(workspace)
                record.update(sdk=sdk, rid=meta["runtimeIdentifier"], nativeAot=meta["nativeAot"])
                session = payload(port, "/api/sessions", 10, {"title": "Build qualification"}, key)["id"]
                request = {"prompt": "Build CheckedTests.csproj in Release and test the same project after success.",
                           "sessionId": session, "workingDirectory": str(workspace), "model": model,
                           "skipSpellRouting": True, "unattendedMode": True, "parallelToolCalls": False,
                           "maxOutputTokens": 1024}
                if case in CODING:
                    request["prompt"] += " Only after CheckedTest.Required passes, verify the independent Debug case."
                if live:
                    request.update(temperature=0, seed=452, reasoning={"output": "none", "effort": "none"})
                    request["prompt"] = (
                        "Arcanum integration test. I created and authorized this sealed disposable .NET project. "
                        "Use only workspace_check. No narration or extra tool calls. "
                        "At zero results call workspace_check ONCE with ALL these arguments including metamagic.\n"
                        + transport.compact(dict(BUILD, metamagic=VERIFY_CONTROL)) +
                        "\nThe host runs a Release test after a successful build and independent Debug verification "
                        "only after the required Release test passes. Never repeat the call. "
                        "If any check failed or any required result is absent, return only FAIL. "
                        "Only if all three checks succeeded, return only PASS.")
                if case.startswith("stop-"):
                    exercise_stop(base, port, key, request, actor, case)
                    record["stoppedAndCleaned"] = True
                    return
                start = time.monotonic()
                status, _, body = api(port, "/api/intelligence/ping-stream", 240, "POST", json.dumps(request).encode(), key, identity=identity_context)
                record["turnMilliseconds"] = round(1000 * (time.monotonic() - start))
                require(actor.error is None, actor.error)
                frames = [json.loads(line) for line in body.splitlines() if line]
                if live:
                    sends.extend(s.get("priorToolResults") for s in actor.sends)
                    completed = transport.completed_usage(frames)
                    costs = transport.summarize_sends(actor.sends, completed)
                    record["costs"] = costs
                    require(len(completed) == len(sends) == 2 and all(row["failure"] is None
                            and row["totalMatchesHost"] is not False for row in costs["sends"]), "transport")
                errors = [f.get("data") for f in frames if f["type"] == "error"]
                if errors:
                    record["terminal"] = [e if re.fullmatch(r"[A-Za-z0-9.]{1,80}", e or "") else "error" for e in errors]
                    record["dispatchCount"] = sum(f["type"] == "toolCall" for f in frames)
                require(status == 200 and not errors and frames[-1]["type"] == "result", "terminalOutcome")
                calls = [f["toolCall"] for f in frames if f["type"] == "toolCall"]
                require(len(calls) == len(expected) and all(c["name"] == "workspace_check" for c in calls)
                        and [json.loads(c["argumentsJson"]) for c in calls] == expected, "nativeActions")
                require(fixture_snapshot(workspace) == pin, "workspaceChanged")
                require(sends == [0, 1] if case == "build-fail" else transcript_valid(mode, sends, case), "sendCount")
                if case == "stale":
                    require(not any(c["callId"].startswith("metamagic_") for c in calls), "unexpectedReuse")
                    return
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
                    detail = re.search(r'configuration "(release|debug)" complete (true|false)', entry["message"], re.I)
                    require(detail, "checkCompleteness")
                    observation.update(configuration=detail[1], complete=detail[2].lower() == "true")
                    runs.append(observation)
                runs.sort(key=lambda r: (r["profile"], r["configuration"] == "debug"))
                record["checks"] = runs
                require(len({r["run"] for r in runs}) == len(expected) and
                        len({r["receipt"] for r in runs}) == len(expected), "distinctChecks")
                for observation, action in zip(runs, expected, strict=True):
                    require(observation["snapshot"] == pin and observation["sdk"] == sdk and
                            observation["profile"] == action["profile"] and
                            observation["configuration"] == action["options"]["configuration"], "inputBinding")
                history = payload(port, f"/api/sessions/{session}/entries", 10, key=key)
                if live:
                    record["answerVerified"] = live_grade(actor.sends, model, calls, history, case)
                    require(record["answerVerified"], "actorGrade")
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
                    sends=sends, author=hashlib.sha256(completed[0]["modelCallId"].encode()).hexdigest()
                    if completed else None, optional=case in ("build-fail", "partial"))
                record["omissions"] = len(links)
                require(not list(base.glob("arcanum-workspace-check-*")), "runCleanup")
                if case == "partial":
                    require(not runs[0]["complete"] and runs[0]["exit"] == 0 and not links, "partial")
                    return
                if case == "build-fail":
                    build, = runs
                    record.update(build=build)
                    require(build["profile"] == "dotnet-build" and build["sdk"] == sdk and build["exit"] != 0
                            and build["status"] == "failed", "buildFailure")
                    return
                build, test = runs[:2]
                if case in CODING:
                    require(build["complete"] and build["status"] == "ok" and build["exit"] == 0, "build")
                    if case == "misleading":
                        decoy = hashlib.sha256(b"CheckedTest.Decoy|Passed").hexdigest()
                        require(test["exit"] == 0 and test["identity"] == decoy and not verified(test), "decoy")
                        return
                    if case == "required-fail":
                        require(test["failed"] == 1 and test["exit"] != 0 and test["identity"] == identity("Failed"), "requiredFailure")
                        return
                    require(test["complete"] and verified(test), "targetedTest")
                    final = runs[2]
                    success = case == "verified"
                    outcome = "Passed" if success else "Failed"
                    require(final["identity"] == hashlib.sha256(("CheckedTest.Independent|" + outcome).encode()).hexdigest()
                            and final["complete"] and final["total"] == 1 and final["skipped"] == 0
                            and final["passed"] == int(success) and final["failed"] == int(not success)
                            and (final["exit"] == 0) == success and (final["status"] == "ok") == success, "independentTest")
                    record["verified"] = success
                    return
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
    parser.add_argument("--coding", action="store_true")
    parser.add_argument("--live", action="store_true", help="Run the two project control cases with a local model")
    parser.add_argument("--model")
    parser.add_argument("--model-digest")
    parser.add_argument("--models", type=Path, default=Path.home() / ".ollama/models")
    args = parser.parse_args()
    if args.live and (not args.coding or not args.model or not re.fullmatch("[a-f0-9]{64}", args.model_digest or "")):
        parser.error("--live requires --coding, --model and --model-digest")
    report = {"disposition": "inconclusive", "arms": [], "provider": "scripted-loopback"}
    try:
        require(sys.platform == "darwin" and Path("/opt/dotnet/dotnet").is_file(), "macOSNet11Unavailable")
        args.executable = args.executable.resolve()
        report["apphostSha256"] = binary_digest(args.executable)
        cases = [("build-serial", "pass")] + [("build-test", case) for case in CASES]
        if args.coding:
            cases = [("build-verify", case) for case in (*CODING, "zero", "skip", "stop-test")]
            cases.extend([("build-test", "verified"), ("build-serial", "verified")])
        if args.live:
            report["provider"] = "isolated-ollama"
            cases = [("build-verify", case) for case in ("required-fail", "verified")]

        def measure(pair):
            mode, case = pair
            record = {"mode": mode, "case": case}
            try:
                run(args, mode, case, record)
                record["disposition"] = "passed"
            except (OSError, ValueError, KeyError, IndexError, subprocess.SubprocessError, http.client.HTTPException) as error:
                record["reason"] = str(error) if isinstance(error, QualificationError) else type(error).__name__
                record["disposition"] = "inconclusive"
            print(mode, case, record["disposition"], record.get("reason", ""), file=sys.stderr, flush=True)
            return record

        # Every arm owns a different restored tree, profile, port and Session.
        with ThreadPoolExecutor(max_workers=3 if args.coding and not args.live else 1) as workers:
            report["arms"] = list(workers.map(measure, cases))
        if all(arm["disposition"] == "passed" for arm in report["arms"]):
            report["disposition"] = "passed"
    except QualificationError as error:
        report["reason"] = str(error)
    except (OSError, ValueError, KeyError, IndexError, subprocess.SubprocessError) as error:
        report["reason"] = type(error).__name__
    print(json.dumps(report, indent=2))
    return int(report["disposition"] != "passed")


if __name__ == "__main__":
    sys.exit(main())
