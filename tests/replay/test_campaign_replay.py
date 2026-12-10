import copy
import importlib.util
import json
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("campaign_replay", ROOT / "scripts/evaluate-campaign-replay.py")
replay = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(replay)


class CampaignReplayTests(unittest.TestCase):
    def setUp(self):
        self.fixture = json.loads((ROOT / "tests/fixtures/replay/citation-archive.json").read_text())

    def test_controlled_traces_account_for_artifacts_and_call_purposes_without_claiming_live_measurement(self):
        result = replay.evaluate(self.fixture)
        self.assertEqual("scriptedReplay", result["traceKind"])
        self.assertEqual(0, result["providerCallsExecuted"])
        self.assertIn("do not measure live model quality", result["notice"])
        results = result["results"]
        self.assertEqual([1, 1, 2], [results[m]["usefulArtifacts"] for m in ("noAtlas", "baseline", "adaptive")])
        self.assertEqual([1, 1, 0], [results[m]["avoidableDuplicateExperimentRequests"] for m in ("noAtlas", "baseline", "adaptive")])
        self.assertEqual([1, 1, 0], [results[m]["omittedAcceptedEvidenceCount"] for m in ("noAtlas", "baseline", "adaptive")])
        self.assertEqual([2, 2, 1], [results[m]["humanInterventions"] for m in ("noAtlas", "baseline", "adaptive")])
        self.assertEqual(0, results["noAtlas"]["modelCalls"]["atlasTotal"])
        self.assertEqual(2, results["noAtlas"]["modelCalls"]["externalCodingAgent"])
        self.assertEqual(7, results["baseline"]["modelCalls"]["atlasTotal"])
        self.assertEqual(7, results["adaptive"]["modelCalls"]["atlasTotal"])
        self.assertEqual(1, results["baseline"]["modelCalls"]["atlasByPurpose"]["investigator"])
        self.assertEqual(2, results["adaptive"]["modelCalls"]["atlasByPurpose"]["investigator"])
        for mode in results.values():
            self.assertEqual(3, mode["externalExperimentsCompleted"])
            self.assertIsNone(mode["usage"]["inputTokens"])
            self.assertIsNone(mode["usage"]["monetaryCost"])
            self.assertEqual(mode["modelCalls"]["atlasTotal"], sum(mode["modelCalls"]["atlasByPurpose"].values()))

    def test_retried_receipt_and_dispatch_do_not_double_count(self):
        baseline = self.fixture["traces"]["baseline"]
        baseline["events"].extend(copy.deepcopy(baseline["events"][:4]))
        result = replay.evaluate(self.fixture)["results"]["baseline"]
        self.assertEqual(7, result["modelCalls"]["atlasTotal"])
        self.assertEqual(3, result["externalExperimentsCompleted"])
        self.assertEqual(3, result["reportsAccepted"])

    def test_conflicting_id_reuse_is_rejected(self):
        trace = self.fixture["traces"]["adaptive"]
        changed = copy.deepcopy(trace["events"][0]); changed["purpose"] = "synthesis"
        trace["events"].append(changed)
        with self.assertRaises(replay.InvalidReplay):
            replay.evaluate(self.fixture)

    def test_deliberate_independent_repetition_is_not_an_avoidable_duplicate(self):
        trace = self.fixture["traces"]["baseline"]
        duplicate = next(e for e in trace["events"] if e["type"] == "experimentRequested")
        duplicate["repeatRationale"] = "Independent replay with a separately recorded seed to check reproducibility."
        result = replay.evaluate(self.fixture)["results"]["baseline"]
        self.assertEqual(0, result["avoidableDuplicateExperimentRequests"])
        self.assertEqual(1, result["justifiedRepeatRequests"])

    def test_receiving_a_report_does_not_mean_accepting_or_evaluating_it(self):
        trace = self.fixture["traces"]["adaptive"]
        trace["events"] = [e for e in trace["events"] if e["id"] != "accept-3"]
        result = replay.evaluate(self.fixture)["results"]["adaptive"]
        self.assertEqual(3, result["reportsReceived"])
        self.assertEqual(2, result["reportsAccepted"])
        self.assertEqual(1, result["usefulArtifacts"])
        self.assertEqual(["r3"], result["artifacts"][1]["unacceptedUsedReportIds"])

    def test_missing_usage_and_partial_history_are_explicit(self):
        trace = self.fixture["traces"]["adaptive"]
        trace.pop("coverage")
        trace["events"][0]["inputTokens"] = 125
        result = replay.evaluate(self.fixture)["results"]["adaptive"]
        self.assertFalse(result["traceCoverage"]["complete"])
        self.assertIsNone(result["usage"]["inputTokens"])
        self.assertEqual(125, result["usage"]["inputTokensKnownSubtotal"])
        self.assertEqual(6, result["usage"]["inputTokensMissingCallCount"])

    def test_rephrased_briefs_without_new_evidence_or_decisions_do_not_inflate_useful_work(self):
        trace = self.fixture["traces"]["adaptive"]
        repeated = copy.deepcopy(next(e for e in trace["events"] if e["type"] == "artifact"))
        repeated.update(id="another-brief-event", artifactId="another-brief", conclusion="The same result in different words.")
        trace["events"].append(repeated)
        result = replay.evaluate(self.fixture)["results"]["adaptive"]
        self.assertEqual(3, result["artifactsProduced"])
        self.assertEqual(2, result["usefulArtifacts"])
        self.assertEqual(1, result["repeatedArtifactsWithoutNewDecision"])

    def test_application_purposes_research_capability_and_interrupted_dispatches_remain_distinct(self):
        trace = self.fixture["traces"]["adaptive"]
        for event in trace["events"]:
            if event["type"] == "modelCall":
                event["researchEnabled"] = event["purpose"] == "investigator"
                if event["purpose"] == "investigator":
                    event["purpose"] = "investigation"
        trace["events"].extend([
            {"id": "evaluation-dispatch", "type": "modelCall", "actor": "atlas", "invocationId": "evaluation-call",
             "purpose": "experimentEvaluation", "researchEnabled": False, "outcome": "completed"},
            {"id": "investigator-lookup", "type": "modelCall", "actor": "atlas", "invocationId": "lookup-call",
             "purpose": "evidenceLookup", "researchEnabled": True, "outcome": "interrupted"},
        ])
        calls = replay.evaluate(self.fixture)["results"]["adaptive"]["modelCalls"]
        self.assertEqual(9, calls["atlasTotal"])
        self.assertEqual(2, calls["atlasByPurpose"]["investigator"])
        self.assertEqual(1, calls["atlasByPurpose"]["experimentEvaluation"])
        self.assertEqual(3, calls["researchEnabledCalls"])
        self.assertEqual(0, calls["researchEnabledMissingCallCount"])
        self.assertEqual(1, calls["interrupted"])
        trace["events"][-1].pop("researchEnabled")
        unknown = replay.evaluate(self.fixture)["results"]["adaptive"]["modelCalls"]
        self.assertIsNone(unknown["researchEnabledCalls"])
        self.assertEqual(2, unknown["researchEnabledKnownSubtotal"])
        self.assertEqual(1, unknown["researchEnabledMissingCallCount"])


if __name__ == "__main__":
    unittest.main()
