"""Closed search grammar. Reconstruct canonical Core graphs from ordered edits."""
from copy import deepcopy
import hashlib
import json

from metamagic_evaluation import PROTOCOL as EVALUATION, require


def _sha(text):
    return hashlib.sha256(text.encode("ascii")).hexdigest()


PROTOCOL = _sha("arcanum.metamagic.search.v2")
GRADER = _sha("arcanum.metamagic.grade.v2")
_AUTHORS = {"retained": "WizardWithReadProposalV1", "guarded": "WizardWithReadProposalV1",
            "single": "WizardWithReadPlanV2", "chain": "WizardWithReadChainV2", "fixed": "WizardWithFixedReadOrderV2"}
_CONTEXTS = {"full": "ContextV1", "history": "RelevantHistoryV2", "recent": "RecentHistoryV2"}
_AXES = {"plan": _AUTHORS, "context": _CONTEXTS, "scope": ("always", "knownPair"), "prompt": ("schema", "hint")}
_BASE = "492016efc1fd91c753677d7a68d45afdae05b6cbfffba9574a31d041f3fe2367"


def _templates():
    source = EVALUATION.with_name("Metamagic.Search.v1.json").read_bytes()
    require(hashlib.sha256(source).hexdigest() ==
            "c2639ea2083563f5b2b064d854ba831e5c4c309a97b81612ec81f8a74148465c", "menuChanged")
    return json.loads(source)["graphs"]


def _graph(state, templates):
    # The only valid redirect is recovery -> guard -> literal read or Wizard.
    graph = deepcopy(templates["baseline" if state["plan"] == "retained" else "guarded"])
    for node in graph["nodes"]:
        if node["id"] == "model":
            node["strategy"] = _AUTHORS[state["plan"]]
        if node["id"] == "context":
            node["strategy"] = _CONTEXTS[state["context"]]
    return graph


def _commit(kind, value):
    return _sha("arcanum.metamagic." + kind + ".v2\0" + json.dumps(value, separators=(",", ":")))


def _compile(lineage):
    require(type(lineage) is list and 1 <= len(lineage) <= 4, "lineage")
    state = dict(version=2, compiler="read-v2", plan=None, context="full", selection="none",
                 adapter="native-read-v1", evidence="receipts-v2", scope="always", prompt="schema")
    templates, parent, seen, canonical = _templates(), _BASE, set(), []
    for step in lineage:
        require(type(step) is dict and set(step) == {"parent", "operations"} and step["parent"] == parent,
                "staleParent")
        operations = step["operations"]
        require(type(operations) is list and 1 <= len(operations) <= len(_AXES), "operations")
        changed = set()
        for op in operations:
            require(type(op) is str and len(op) <= 32, "operation")
            axis, _, value = op.partition(":")
            require(axis in _AXES and value in _AXES[axis] and axis not in changed and state[axis] != value,
                    "invalidEdit")
            changed.add(axis)
            state[axis] = value
        require(state["plan"] is not None, "missingPlan")
        state["selection"] = "fixed" if state["plan"] == "fixed" else "none"
        canonical.append(dict(parent=parent, operations=list(operations)))
        graph = _graph(state, templates)
        parent = _commit("revision", dict(state, graph=graph))
        require(parent not in seen, "cycle")
        seen.add(parent)
    return dict(state, lineage=canonical), parent


def _verified(manifest):
    require(type(manifest) is dict and type(manifest.get("version")) is int, "manifest")
    result = _compile(manifest.get("lineage"))
    require(result[0] == manifest, "manifestMismatch")
    return result


def extend(manifest, operations):
    lineage, parent = [], _BASE
    if manifest is not None:
        validated, parent = _verified(manifest)
        lineage = validated["lineage"]
    return _compile([*lineage, dict(parent=parent, operations=operations)])[0]


def validate(manifest):
    return _verified(manifest)[0]


def revision(manifest):
    return _BASE if manifest is None else _verified(manifest)[1]


def patch(manifest):
    return _commit("patch", validate(manifest))
