#!/usr/bin/env python3
"""Score recorded research traces without executing providers, experiments or tools.

The bundled fixture is a controlled replay, not a live model benchmark. Counts
describe its explicitly scripted events; they do not estimate model efficacy.
"""
from __future__ import annotations

import argparse
import json
from collections import Counter
from pathlib import Path
from typing import Any

PURPOSES = ("investigator", "planning", "synthesis", "experimentEvaluation", "evidenceLookup", "other")


class InvalidReplay(ValueError):
    pass


def unique_events(events: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Identical delivery retries do not create extra work; conflicting IDs fail."""
    seen: dict[str, dict[str, Any]] = {}
    result = []
    for event in events:
        identifier = event.get("id")
        if not isinstance(identifier, str) or not identifier:
            raise InvalidReplay("Every event needs a nonempty ID.")
        if identifier in seen:
            if seen[identifier] != event:
                raise InvalidReplay(f"Event {identifier!r} was replayed with different content.")
            continue
        seen[identifier] = event
        result.append(event)
    return result


def evaluate_trace(scenario: dict[str, Any], trace: dict[str, Any]) -> dict[str, Any]:
    reports = {r["id"]: r for r in scenario["reports"]}
    if len(reports) != len(scenario["reports"]):
        raise InvalidReplay("Report IDs must be unique.")
    requirements = {a["id"]: a for a in scenario["artifactRequirements"]}
    accepted: set[str] = set(scenario.get("initialAcceptedReports", []))
    if not accepted <= reports.keys():
        raise InvalidReplay("An initial accepted report is missing from the fixture.")
    calls: dict[str, dict[str, Any]] = {}
    experiments: set[str] = set()
    receipts: set[str] = set()
    artifact_ids: set[str] = set()
    artifact_signatures: set[tuple[Any, ...]] = set()
    artifacts = []
    interventions = []
    duplicate_requests = []
    justified_repeats = []
    for event in unique_events(trace["events"]):
        kind = event.get("type")
        if kind == "modelCall":
            invocation = event["invocationId"]
            if invocation in calls:
                if calls[invocation] != {k: v for k, v in event.items() if k != "id"}:
                    raise InvalidReplay("A model invocation has conflicting dispatch records.")
                continue
            if event.get("actor") not in ("atlas", "codingAgent"):
                raise InvalidReplay("Model calls identify Atlas or the external coding agent.")
            if event.get("outcome") not in ("completed", "failed", "cancelled", "interrupted"):
                raise InvalidReplay("A dispatch needs its observed terminal outcome.")
            if event.get("researchEnabled") is not None and not isinstance(event["researchEnabled"], bool):
                raise InvalidReplay("Research capability is a boolean, or null when not recorded.")
            for token_field in ("inputTokens", "outputTokens"):
                value = event.get(token_field)
                if value is not None and (not isinstance(value, int) or isinstance(value, bool) or value < 0):
                    raise InvalidReplay("Token usage is a nonnegative integer or null when unavailable.")
            calls[invocation] = {k: v for k, v in event.items() if k != "id"}
        elif kind in ("reportReceived", "reportAccepted"):
            if event["reportId"] not in reports:
                raise InvalidReplay("A receipt refers to an unknown report.")
            receipts.add(event["reportId"])
            if kind == "reportAccepted":
                accepted.add(event["reportId"])
        elif kind == "experimentRequested":
            prior = sorted(r for r in accepted if reports[r]["experimentKey"] == event["experimentKey"])
            if prior:
                entry = {"eventId": event["id"], "experimentKey": event["experimentKey"], "acceptedReportIds": prior}
                if str(event.get("repeatRationale", "")).strip():
                    justified_repeats.append(entry | {"rationale": event["repeatRationale"]})
                else:
                    duplicate_requests.append(entry)
        elif kind == "experimentCompleted":
            experiments.add(event["experimentId"])
        elif kind == "humanIntervention":
            interventions.append({"eventId": event["id"], "reason": event["reason"]})
        elif kind == "artifact":
            identifier = event["artifactId"]
            if identifier in artifact_ids:
                raise InvalidReplay("An artifact needs a distinct revision ID when rewritten.")
            artifact_ids.add(identifier)
            requirement = requirements.get(event["requirementId"])
            if requirement is None:
                raise InvalidReplay("An artifact has no predeclared evaluation requirement.")
            evidence = set(event.get("inspectedReportIds", []))
            if not evidence <= reports.keys():
                raise InvalidReplay("An artifact claims to inspect an unknown report.")
            required = set(requirement["requiredReportIds"])
            if not required <= reports.keys():
                raise InvalidReplay("An artifact requirement references an unknown report.")
            missing = sorted(required - evidence)
            omitted_accepted = sorted((required & accepted) - evidence)
            unaccepted = sorted(evidence - accepted)
            criteria = event.get("criterionResults", {})
            unresolved = [c for c in requirement["requiredCriteria"] if criteria.get(c) not in ("pass", "fail", "inconclusive")]
            reasons = []
            if missing:
                reasons.append("Required evidence was not inspected: " + ", ".join(missing))
            if unresolved:
                reasons.append("Criteria were not assessed: " + ", ".join(unresolved))
            if unaccepted:
                reasons.append("Reports were used before acceptance: " + ", ".join(unaccepted))
            if event.get("nextAction") not in requirement["allowedNextActions"]:
                reasons.append("The next action does not address the declared decision.")
            if not str(event.get("conclusion", "")).strip():
                reasons.append("The artifact has no stated conclusion.")
            signature = (requirement["id"], tuple(sorted(evidence)), tuple(sorted(criteria.items())), event.get("nextAction"))
            repeated = signature in artifact_signatures
            artifact_signatures.add(signature)
            if repeated:
                reasons.append("This repeats the same evidence, criteria and next action without a new decision.")
            artifacts.append({"id": identifier, "requirementId": requirement["id"], "useful": not reasons,
                              "reasons": reasons, "omittedAcceptedReportIds": omitted_accepted, "unacceptedUsedReportIds": unaccepted,
                              "repeatsPriorArtifact": repeated})
        else:
            raise InvalidReplay(f"Unknown event type: {kind!r}")

    atlas_calls = [c for c in calls.values() if c["actor"] == "atlas"]
    coding_calls = [c for c in calls.values() if c["actor"] == "codingAgent"]
    def purpose(call):
        value = call.get("purpose")
        # The application ledger calls the initial investigator dispatch
        # 'investigation'; retain the original fixture's display label too.
        value = "investigator" if value == "investigation" else value
        return value if value in PURPOSES else "other"
    by_purpose = Counter(purpose(c) for c in atlas_calls)
    recorded_research_flags = [c["researchEnabled"] for c in atlas_calls if c.get("researchEnabled") is not None]
    token_usage = {}
    for field in ("inputTokens", "outputTokens"):
        known = [c[field] for c in calls.values() if c.get(field) is not None]
        token_usage[field] = sum(known) if len(known) == len(calls) else None
        token_usage[field + "KnownSubtotal"] = sum(known) if known else None
        token_usage[field + "MissingCallCount"] = len(calls) - len(known)
    return {
        "label": trace["label"], "traceCoverage": trace.get("coverage", {"complete": False, "description": "Coverage was not specified; do not treat these counts as lifetime totals."}),
        "modelCalls": {"atlasTotal": len(atlas_calls), "atlasByPurpose": {p: by_purpose[p] for p in PURPOSES},
                       "externalCodingAgent": len(coding_calls), "combinedRecorded": len(calls),
                       "failedOrCancelled": sum(c["outcome"] in ("failed", "cancelled") for c in calls.values()),
                       "interrupted": sum(c["outcome"] == "interrupted" for c in calls.values()),
                       "researchEnabledCalls": sum(recorded_research_flags) if len(recorded_research_flags) == len(atlas_calls) else None,
                       "researchEnabledKnownSubtotal": sum(recorded_research_flags) if recorded_research_flags else None,
                       "researchEnabledMissingCallCount": len(atlas_calls) - len(recorded_research_flags),
                       "investigatorCallsAreIncludedInAtlasTotal": True},
        "usage": token_usage | {"monetaryCost": None, "costNotice": "No price or unreported usage was estimated."},
        "externalExperimentsCompleted": len(experiments),
        "reportsReceived": len(receipts), "reportsAccepted": len(accepted),
        "artifactsProduced": len(artifacts), "usefulArtifacts": sum(a["useful"] for a in artifacts),
        "artifacts": artifacts,
        "repeatedArtifactsWithoutNewDecision": sum(a["repeatsPriorArtifact"] for a in artifacts),
        "omittedAcceptedEvidenceCount": sum(len(a["omittedAcceptedReportIds"]) for a in artifacts),
        "avoidableDuplicateExperimentRequests": len(duplicate_requests), "duplicateExperimentDetails": duplicate_requests,
        "justifiedRepeatRequests": len(justified_repeats), "justifiedRepeatDetails": justified_repeats,
        "humanInterventions": len(interventions), "interventionDetails": interventions,
    }


def evaluate(document: dict[str, Any]) -> dict[str, Any]:
    if document.get("formatVersion") != 1 or document.get("traceKind") not in ("scriptedReplay", "recordedReplay"):
        raise InvalidReplay("Expected a version 1 scriptedReplay or recordedReplay document.")
    modes = document.get("traces", {})
    if not modes:
        raise InvalidReplay("At least one recorded trace is required.")
    return {
        "formatVersion": 1, "scenarioId": document["scenario"]["id"], "traceKind": document["traceKind"],
        "providerCallsExecuted": 0,
        "notice": "Offline event replay only. Scripted comparisons test accounting and evidence requirements; they do not measure live model quality, actual token cost, speed, or Atlas effectiveness.",
        "results": {name: evaluate_trace(document["scenario"], trace) for name, trace in modes.items()},
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("fixture", type=Path)
    parser.add_argument("--output", type=Path, help="Write complete JSON results; otherwise print them.")
    args = parser.parse_args()
    result = evaluate(json.loads(args.fixture.read_text(encoding="utf-8")))
    serialized = json.dumps(result, indent=2, ensure_ascii=False) + "\n"
    if args.output:
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(serialized, encoding="utf-8")
        print(f"Wrote offline replay results to {args.output}. No provider calls were executed.")
    else:
        print(serialized, end="")


if __name__ == "__main__":
    main()
