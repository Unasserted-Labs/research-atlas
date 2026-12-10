import { ArrowUpRight } from 'lucide-react';
import { useEffect, useState } from 'react';
import { safeUrl, serverDate } from './api';
import { campaignsApi } from './campaignsApi';
import type { CampaignDetail } from './campaignsApi';
import type { AgentCampaignPayload, AgentEvidencePayload, AgentExperimentPayload, AgentImportPayload, AgentInvestigationPayload, AgentSubmission, AgentSubmissionDetail } from './integrationsApi';
import './agent-submissions.css';

function TextSection({ title, children }: { title: string; children: string }) {
  return <section className="agent-submission-section"><h5>{title}</h5><p>{children}</p></section>;
}

function LinkedExperiment({ payload }: { payload: AgentExperimentPayload }) {
  const [detail, setDetail] = useState<CampaignDetail | null>(null);
  useEffect(() => {
    if (!payload.campaignId) return;
    const controller = new AbortController();
    campaignsApi.detail(payload.campaignId, controller.signal).then(setDetail).catch(() => {});
    return () => controller.abort();
  }, [payload.campaignId, payload.experimentId, payload.milestoneId]);
  const experiment = detail?.lifecycle?.experiments.find(item => item.id === payload.experimentId);
  const milestone = detail?.lifecycle?.milestones.find(item => item.id === (payload.milestoneId || experiment?.milestoneId));
  return <section className="agent-submission-section agent-linked-experiment"><h5>Research this report addresses</h5>
    {payload.experimentId && <p><strong>{experiment?.title || 'Saved experiment'}</strong><small>Experiment reference: {payload.experimentId}</small></p>}
    {(payload.milestoneId || milestone) && <p><strong>Milestone: {milestone?.title || 'Saved milestone'}</strong><small>Milestone reference: {payload.milestoneId || milestone?.id}</small></p>}
    {experiment && <details><summary>Original experiment criteria</summary><TextSection title="Success criteria">{experiment.successCriteria}</TextSection><TextSection title="Failure criteria">{experiment.failureCriteria}</TextSection><TextSection title="Measurements to collect">{experiment.measurements}</TextSection></details>}
    <p className="field-hint">The agent’s claimed outcome is retained as reported. Atlas evaluates the measurements against the experiment criteria separately.</p>
  </section>;
}

export function SubmissionAge({ submission }: { submission: AgentSubmission }) {
  const timestamp = serverDate(submission.createdAt);
  const seconds = Math.max(0, Math.floor((Date.now() - timestamp.getTime()) / 1000));
  if (!Number.isFinite(seconds)) return null;
  const age = seconds < 60 ? `${seconds}s` : seconds < 3600 ? `${Math.floor(seconds / 60)}m` : seconds < 86400 ? `${Math.floor(seconds / 3600)}h` : `${Math.floor(seconds / 86400)}d`;
  const pending = submission.status === 'pendingReview' || submission.status === 'pendingApproval';
  return <time className="agent-submission-age" dateTime={timestamp.toISOString()} title={`Submitted ${timestamp.toLocaleString()}`}>{pending ? 'Awaiting review' : 'Submitted'} · {age} ago</time>;
}

export function AgentSubmissionContent({ detail }: { detail: AgentSubmissionDetail }) {
  if (detail.request.kind === 'campaign') {
    const payload = detail.payload as AgentCampaignPayload;
    const context = { auto: 'Automatic', economy: 'Economy · up to 16,384 input tokens', balanced: 'Balanced · up to 32,768 input tokens', extended: 'Extended · up to 65,536 input tokens', maximum: 'Maximum · configured provider limit' }[payload.contextProfile || 'balanced'];
    return <div className="agent-campaign-submission">
      <TextSection title="Research objective">{payload.objective}</TextSection>
      <section className="agent-submission-section"><h5>Requested research allowance</h5><dl className="agent-campaign-budget" aria-label="Requested research allowance">
        <div><dt>Model calls</dt><dd>{payload.budget.maxModelCalls}</dd></div>
        <div><dt>Research calls</dt><dd>{payload.budget.maxResearchCalls}</dd></div>
        <div><dt>Routine tasks</dt><dd>{payload.budget.maxTasks}</dd></div>
        <div><dt>Active time</dt><dd>{payload.budget.maxDurationMinutes} min</dd></div>
        <div className="agent-campaign-context"><dt>Context per model request</dt><dd>{context}</dd></div>
      </dl></section>
      <p className="field-hint">Accepting creates a research conversation and authorizes initial planning with your selected model. Atlas reviews saved knowledge, then asks you to approve new research areas. Routine work stays within those areas and this allowance.</p>
      <p className="field-hint">Call limits are not token or currency estimates. Research-enabled calls are included in the model-call allowance and can contain several searches.</p>
    </div>;
  }
  if (detail.request.kind === 'experiment') {
    const payload = detail.payload as AgentExperimentPayload;
    return <div className="agent-experiment-submission">
      <div className="agent-experiment-outcome"><span>Agent-reported outcome</span><strong>{payload.outcome === 'passed' ? 'Passed' : payload.outcome === 'failed' ? 'Failed' : 'Inconclusive'}</strong><span>Unverified report</span></div>
      {(payload.experimentId || payload.milestoneId) && <LinkedExperiment payload={payload}/>}
      <TextSection title="Research question">{payload.question}</TextSection>
      <TextSection title="Setup">{payload.setup}</TextSection>
      <TextSection title="Procedure">{payload.procedure}</TextSection>
      <TextSection title="Success and failure criteria">{payload.expectedOutcome}</TextSection>
      <TextSection title="Observed result">{payload.observedOutcome}</TextSection>
      <TextSection title="Limitations">{payload.limitations || 'No limitations were supplied by the agent.'}</TextSection>
      <TextSection title="Code revision">{payload.codeRevision || 'No code revision was supplied.'}</TextSection>
      <section className="agent-submission-section"><h5>Artifact pointers</h5>{payload.artifactUrls.length ? <ul className="agent-artifact-list">{payload.artifactUrls.map(url => <li key={url}>{safeUrl(url) ? <a href={safeUrl(url)} target="_blank" rel="noopener noreferrer">{url}<ArrowUpRight size={14}/></a> : <span>{url}</span>}</li>)}</ul> : <p>No artifact links were supplied.</p>}</section>
      <p className="field-hint">Accepting saves the actual report as a low-confidence, unverified experiment. Atlas does not fetch artifacts, execute code, validate this outcome, or resume research. You can explicitly resume the campaign after reviewing the evidence.</p>
    </div>;
  }
  if (detail.request.kind === 'import') {
    const payload = detail.payload as AgentImportPayload;
    return <><label>Submitted Markdown<textarea aria-label="Submitted research Markdown" className="agent-submitted-text" readOnly value={payload.markdown} rows={12} spellCheck={false}/></label>{payload.instructions && <label>Agent-supplied import instructions<textarea aria-label="Submitted import instructions" readOnly value={payload.instructions} rows={4}/></label>}<p className="field-hint">Accepting starts analysis with your selected model. You will review and apply the draft separately.</p></>;
  }
  if (detail.request.kind === 'evidence') {
    const payload = detail.payload as AgentEvidencePayload;
    return <><p className="agent-note-kind"><strong>Proposed note type:</strong> {(payload.kind || 'finding').replace(/([a-z])([A-Z])/g, '$1 $2')}</p><div className="agent-submitted-evidence">{payload.text || payload.title}</div>{payload.url && safeUrl(payload.url) && <a href={safeUrl(payload.url)} target="_blank" rel="noopener noreferrer" className="text-button agent-submitted-url">Unverified source pointer: {payload.url}<ArrowUpRight size={14}/></a>}</>;
  }
  const payload = detail.payload as AgentInvestigationPayload;
  return <><TextSection title="Research question">{payload.question}</TextSection><TextSection title="Why this investigation">{payload.rationale}</TextSection></>;
}
