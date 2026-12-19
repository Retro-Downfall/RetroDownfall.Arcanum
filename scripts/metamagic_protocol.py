"""Pre-register a measurement design. This module cannot grade, select or publish.

The independent owner assigns stable, field-separated keyed commitments to the private
catalogue before search. Never send task data or the commitment key to this module.
Retain the pin outside the experiment and rebuild the lock from the same catalogue
at final exposure. A digest cannot attest to the owner's grouping or sample design.
"""
import hashlib
import json
from collections import Counter

import metamagic_evaluation as v1
from metamagic_evaluation import identity, require


PROTOCOL = v1.PROTOCOL.with_name("Metamagic.Evaluation.v2.json")
PIN = "e4bebe1334b503dcca101a02e070f315f110f0ce4d16dd2ed11b867cd5c3ef73"
BINDINGS = (*v1.BINDINGS, "hardware", "ordinaryBuild", "incumbent", "eligibility",
            "assignmentSchedule", "pilotPrecision", "runCeilings")
COMMITMENTS = ("id", "family", "repository", "duplicates", "workspace", "promptGroup", "taskAndGrade")


def digest(value):
    wire = json.dumps(value, allow_nan=False, sort_keys=True, separators=(",", ":")).encode()
    return hashlib.sha256(b"arcanum.metamagic.evaluation.v2\0" + wire).hexdigest()


def policy():
    rules = json.loads(PROTOCOL.read_text(encoding="utf-8"))
    require(digest(rules) == PIN and rules["releaseGateV1"] == v1.digest(v1.policy()), "protocolDrift")
    return rules


def freeze(members, environment):
    """Return only aggregate commitments. A small synthetic lock is useful but never powered."""
    rules = policy()
    require(type(environment) is dict and set(environment) == set(BINDINGS)
            and all(map(identity, environment.values())), "environment")
    owners = {}
    partitions = {split: {} for split in rules["splits"]}
    families = {split: {} for split in partitions}
    for row in members:
        require(type(row) is dict and set(row) == {*COMMITMENTS, "split", "stratum"}
                and all(identity(row[key]) for key in COMMITMENTS), "commitments")
        split, stratum = row["split"], row["stratum"]
        require(split in rules["splits"] and stratum in rules["strata"], "partition")
        family = row["family"]
        for key in COMMITMENTS:
            group = (key, row[key])
            require(key != "id" or group not in owners, "duplicateId")
            require(owners.setdefault(group, (split, family, stratum)) == (split, family, stratum),
                    "partitionLeak")
        partitions[split][row["id"]] = digest(row)
        families[split][family] = stratum

    counts = {}
    for split, assignments in partitions.items():
        by_stratum = Counter(families[split].values())
        require(set(by_stratum) == set(rules["strata"]), "missingStratum")
        counts[split] = dict(tasks=len(assignments), families=len(families[split]), strata=dict(by_stratum))
    return _lock(rules, digest(environment), counts, {name: digest(items) for name, items in partitions.items()})


def _lock(rules, environment, counts, partitions):
    require(identity(environment) and type(counts) is dict and type(partitions) is dict
            and set(partitions) == set(rules["splits"]) == set(counts)
            and all(map(identity, partitions.values())), "measurementLock")
    for row in counts.values():
        require(type(row) is dict and set(row) == {"tasks", "families", "strata"}
                and type(row["strata"]) is dict and set(row["strata"]) == set(rules["strata"])
                and all(v1.count(v) and v > 0 for v in row["strata"].values())
                and v1.count(row["tasks"]) and v1.count(row["families"])
                and row["tasks"] >= row["families"] == sum(row["strata"].values()), "sampleCounts")
    floor = rules["sampling"]["minimumFamiliesPerCriticalStratum"]
    return dict(version=2, policy=PIN, ordinaryCommit=rules["ordinaryCommit"],
                environment=environment, counts=counts, partitions=partitions,
                meetsFamilyFloor=min(counts["final"]["strata"].values()) >= floor)


def verify(lock, pin):
    """Check an independently retained pin against a freshly rebuilt lock. No activation rights."""
    require(type(lock) is dict and identity(pin) and digest(lock) == pin, "measurementLock")
    expected = _lock(policy(), lock.get("environment"), lock.get("counts"), lock.get("partitions"))
    require(digest(expected) == pin, "measurementLock")
    return expected


def read_v1(report):
    """Display historical read diagnostics without manufacturing v2 evidence for a scalar count."""
    require(type(report) is dict and report.get("contract") == "metamagic-guarded-read-v1"
            and type(report.get("pairs")) is list, "legacyReport")
    rows = []
    for matched in report["pairs"]:
        require(type(matched) is list, "legacyPair")
        for arm in matched:
            require(type(arm) is dict and arm.get("mode") in ("ordinary", "retained", "guarded")
                    and type(arm.get("sends")) is list and all(type(s) is dict for s in arm["sends"]),
                    "legacyArm")
            count = arm.get("certifiedOmissions")
            require(count is None or (type(count) is int and count in (0, 1)), "legacyCount")
            rows.append(dict(mode=arm["mode"], reportedOmissions=count,
                             physicalAttempts=sum(not s.get("rejected") for s in arm["sends"])))
    return rows
