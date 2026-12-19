"""Installed operator smoke with disposable signing key, profile and synthetic observations only."""
import argparse
import base64
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import uuid

import metamagic_evaluation as ev
import metamagic_final as final
import metamagic_search as search
import qualify_metamagic as read


def item(key, split):
    return dict(id=key, family=key, repository=key, duplicates=key, workspace=ev.digest(["workspace", key]),
                stratum="read", split=split, weight=1)


def fixture(plan, generation):
    rows = []
    for assignment in ev.assignments(plan):
        run = ev.digest([generation, assignment["id"]])
        guarded = assignment["arm"] in ("guarded", "combined")
        sends = [ev.send(run, i, "main", {"total_tokens": 1000 if guarded else 3000},
                         account=ev.digest([run, i, "account"]), accounting_tokens=1000 if guarded else 3000)
                 for i in range(2 if guarded else 3)]
        rows.append(ev.cell(assignment, run, "verified", 1000, sends, "hit" if guarded else "none"))
    return rows, dict.fromkeys(ev.policy()["invariants"], True), None


def synthetic(path, contract, sign, publish, choice):
    reserved = [item(choice + "f" + str(i), "final") for i in range(1024)]
    catalog = [item(choice + "pilot", "pilot")]
    for split in ("search", "validation"):
        catalog.extend(item(choice + split + str(i), split) for i in range(1024))
    env = {k: ev.digest(["fixture", k]) for k in ev.BINDINGS}
    env.update(runtime=contract, grader=ev.digest(ev.policy()["grading"]))
    sealed = [{k: ev.digest([k, t[k]]) for k in ("repository", "family", "duplicates", "workspace", "id")}
              for t in reserved]
    spec = search.freeze(*(ev.freeze(catalog, env, split, "cold", sealed=sealed)
                           for split in ("search", "validation")))
    result = search.run(spec, ev.digest(spec), lambda _: search.proposal([choice], 0, 0, "0"), fixture)
    ev.require(result["outcome"] == "inactive", "syntheticSearch")
    checks = {t["id"]: dict(kind="read", workspace=t["workspace"], marker="ok", reads=["a", "b"]) for t in reserved}

    def observe(plan, fence):
        ev.require(fence(), "lost")
        rows, holds, price = fixture(plan, "final")
        facts = [dict(checks[r["task"]], run=r["run"], assignment=r["id"], grader=env["grader"]) for r in rows]
        return rows, holds, facts, price

    report = final.execute(path, result, ev.digest(result), spec, ev.policy()["graphs"]["baseline"], catalog,
                           reserved, checks, contract, sign, publish, observe)
    ev.require(report["outcome"] == "pass", "syntheticFinal")
    return report["qualification"]


def run(args):
    executable = args.executable.resolve(strict=True)
    ev.require(sys.platform == "darwin" and not os.environ.get("CI"), "localMacOnly")
    with tempfile.TemporaryDirectory(prefix="metamagic-operator-") as temp:
        root = Path(temp).resolve()
        profile = root / "arcanum-tests/profile/.config/arcanum"
        profile.mkdir(parents=True)
        workspace = root / "workspace"
        workspace.mkdir()
        port = read.reserve_host_port()
        read.write_configuration(profile, read.reserve_host_port(), port, "fixture:local", workspace, 65536, None)

        def openssl(*options, data=None):
            return subprocess.run(["/usr/bin/openssl", *options], input=data, check=True,
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE).stdout

        key = root / "grader.pem"
        key.write_bytes(openssl("ecparam", "-name", "prime256v1", "-genkey", "-noout"))
        key.chmod(0o600)
        args.grader_public_key = base64.b64encode(openssl("ec", "-in", key, "-pubout", "-outform", "DER")).decode()

        def sign(data):
            return openssl("dgst", "-sha256", "-sign", key, data=data)

        with read.installed_host(args, root, profile, workspace, port, "ordinary") as (token, meta):
            path = "/api/metamagic"
            ev.require(read.api(port, path, 10)[0] == 401, "authentication")
            initial = read.payload(port, path, 10, key=token)
            ev.require(initial["generation"] == 0 and initial["effectiveRevision"] == "ordinary", "initial")

            def publish(envelope):
                read.payload(port, path + "/qualification", 60, envelope, token)

            def cli(*command):
                env = dict(PATH="/usr/bin:/bin:/usr/sbin:/sbin", TMPDIR=str(root), DOTNET_ENVIRONMENT="Testing",
                           ASPNETCORE_ENVIRONMENT="Testing", ARCANUM_TEST_HOME=str(profile.parent.parent),
                           ARCANUM_TEST_IN_MEMORY_CREDENTIALS="1", ARCANUM_NO_AUTO_SERVE="1",
                           ARCANUM_METAMAGIC_FIXTURE_KEY="local-qualification-only")
                proc = subprocess.run([executable, "metamagic", *command, "--json", "--plain"], cwd=workspace,
                                      env=env, capture_output=True, timeout=60)
                ev.require(proc.returncode == 0, "cli" + command[0] + str(proc.returncode))
                return json.loads(proc.stdout)

            ev.require(cli("status")["generation"] == 0, "cliStatus")
            ids = [synthetic(root / name, initial["contract"], sign, publish, name)
                   for name in ("guarded", "combined")]
            for index, (action, target, expected) in enumerate([
                    ("activate", ids[0], "guarded"), ("activate", ids[1], "combined"),
                    ("rollback", None, "guarded"), ("revoke", ids[0], "ordinary"), ("ordinary", None, "ordinary")]):
                cmd = [action, "--expected-generation", str(index), "--command-id", str(uuid.uuid4())]
                if target:
                    cmd.extend(["--qualification", target])
                status = cli(*cmd)
                ev.require(status == cli(*cmd) and status["generation"] == index+1, "replay")
                ev.require(status["effectiveRevision"] == ev.policy()["graphs"].get(expected, expected), action)
            print(json.dumps(dict(rid=meta["runtimeIdentifier"], nativeAot=True, generations=5,
                                  fixture="synthetic", modelCalls=0, active="ordinary")))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--executable", required=True, type=Path)
    run(parser.parse_args())
