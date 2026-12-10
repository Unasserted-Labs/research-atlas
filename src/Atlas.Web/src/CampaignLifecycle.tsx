import { useState } from 'react';
import { BookOpen, Check, ChevronDown, Copy, FlaskConical, LoaderCircle, Target } from 'lucide-react';
import { errorMessage, safeUrl, serverDate } from './api';
import { campaignsApi } from './campaignsApi';
import type { CampaignDecision, CampaignDetail, CampaignEvidenceReceipt, CampaignExperiment } from './campaignsApi';
import { copyText } from './conversationsApi';

const actionLabels: Record<CampaignDecision['action'], string> = {
  reuse: 'Use saved evidence', investigate: 'Investigate a new question', experiment: 'Run a concrete experiment',
  implement: 'Build the next prototype', reconsider: 'Reconsider the current approach',
  conclude: 'Conclude this question', blocked: 'Resolve a blocker',
};
function humanize(value: string) { return value.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, letter => letter.toUpperCase()); }

export function CampaignDirection({ detail }: { detail: CampaignDetail }) {
  const lifecycle = detail.lifecycle;
  if (!lifecycle) return null;
  const milestone = lifecycle.milestones.find(item => item.id === lifecycle.currentMilestoneId);
  const next = lifecycle.nextAction;
  if (!milestone && !next) return null;
  return <section className="campaign-current-direction" aria-label="Current research direction">
    {milestone && <div className="campaign-milestone-summary"><Target size={18}/><div><span>Current milestone</span><h4>{milestone.title}</h4><p>{milestone.question}</p>{milestone.outcomeSummary && <p>{milestone.outcomeSummary}</p>}</div></div>}
    {next && <div className="campaign-next-decision"><strong>Next: {actionLabels[next.action] || humanize(next.action)}</strong>{next.question && <p>{next.question}</p>}{next.rationale && <p className="field-hint">{next.rationale}</p>}</div>}
  </section>;
}

function EvidenceReferences({ title, ids, receipts, onSelect, empty }: { title: string; ids: string[]; receipts: CampaignEvidenceReceipt[]; onSelect: (nodeId: string, evidence?: boolean) => void; empty: string }) {
  return <section className="campaign-evidence-group"><h5>{title} · {ids.length}</h5>{ids.length ? <ul>{ids.map(id => { const receipt = receipts.find(item => item.id === id); return <li key={id}>{receipt ? <><button className="text-button" onClick={() => onSelect(receipt.nodeId, true)}><BookOpen size={14}/>{receipt.title}</button>{receipt.assessment && <p>{receipt.assessment}</p>}</> : <span>Saved evidence reference unavailable in this view</span>}</li>; })}</ul> : <p className="field-hint">{empty}</p>}</section>;
}

export function CampaignBriefBasis({ detail, onSelect }: { detail: CampaignDetail; onSelect: (nodeId: string, evidence?: boolean) => void }) {
  const review = [...(detail.reviews || [])].filter(item => item.completedAt && ['completed', 'partial'].includes(item.status)).sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0];
  if (!review) return null;
  const receipts = detail.evidenceReceipts || [];
  const freshTasks = detail.tasks.filter(task => review.newInvestigationTaskIds?.includes(task.id));
  const decision = detail.lifecycle?.decisions.find(item => item.reviewId === review.id);
  const priorAssessments = review.reusedEvidenceAssessments || [];
  const evidenceIds = [...new Set([...review.includedEvidenceIds, ...review.evaluatedEvidenceIds, ...review.appliedEvidenceIds, ...review.omittedEvidenceIds, ...priorAssessments.map(item => item.receiptId)])];
  return <section className="campaign-brief-basis" aria-label="What produced this brief">
    <h4>What produced this brief</h4>
    <p className="campaign-brief-origin"><strong>{humanize(review.phase)}</strong><time dateTime={review.completedAt!}>{serverDate(review.completedAt!).toLocaleString()}</time></p>
    {review.freshResearchPerformed == null ? <p className="field-hint">Fresh-investigation provenance was not recorded for this earlier brief.</p> : review.freshResearchPerformed ? <p><strong>{review.newInvestigationTaskIds?.length || freshTasks.length} new completed investigation{(review.newInvestigationTaskIds?.length || freshTasks.length) === 1 ? '' : 's'} informed this review.</strong></p> : <p>No newly completed investigation informed this review. Atlas assessed the saved research and experiment evidence available to it.</p>}
    {review.decisionRationale && <p>{review.decisionRationale}</p>}
    {decision && <p className="field-hint">Research decision: {actionLabels[decision.action] || humanize(decision.action)}. {decision.rationale}</p>}
    {freshTasks.length > 0 && <ul className="campaign-new-investigations">{freshTasks.map(task => <li key={task.id}>{task.question}</li>)}</ul>}
    <details className="campaign-evidence-coverage"><summary>Evidence used and still outstanding<ChevronDown size={15}/></summary>
      <p className="field-hint">A complete report being included in the review is separate from Atlas evaluating it or using it to make a decision. A prior assessment is derived context from an earlier review; it does not mean the original report was reread or independently verified.</p>
      {evidenceIds.length ? <div className="campaign-table-scroll"><table className="campaign-evidence-table">
        <caption>{review.omittedEvidenceIds.length} accepted report{review.omittedEvidenceIds.length === 1 ? '' : 's'} still awaiting evaluation at this review</caption>
        <thead><tr><th scope="col">Experiment report</th><th scope="col">Included</th><th scope="col">Evaluated now</th><th scope="col">Used</th></tr></thead>
        <tbody>{evidenceIds.map(id => {
          const receipt = receipts.find(item => item.id === id);
          const prior = priorAssessments.find(item => item.receiptId === id);
          return <tr key={id}><th scope="row">
            {receipt ? <button className="text-button" onClick={() => onSelect(receipt.nodeId, true)}><BookOpen size={14}/>{receipt.title}</button> : prior?.title || 'Saved evidence reference unavailable in this view'}
            {prior && <div className="campaign-prior-assessment">
              <p><strong>Prior assessment</strong> · Evaluated <time dateTime={prior.evaluatedAt}>{serverDate(prior.evaluatedAt).toLocaleString()}</time></p>
              <p>{prior.assessment}</p><p>{prior.provenance}</p>
              {prior.reviewSummary && <details><summary>Earlier review summary</summary><p>{prior.reviewSummary}</p>{prior.reviewSummaryTruncated && <p className="field-hint">This is an excerpt of the earlier review, not its complete analysis.</p>}</details>}
            </div>}
            {receipt?.assessment && receipt.lastReviewId === review.id && <p>{prior && <strong>Current review: </strong>}{receipt.assessment}</p>}
          </th><td>{review.includedEvidenceIds.includes(id) ? prior ? 'Original report and prior assessment' : 'Original report' : prior ? 'Prior assessment' : 'No'}</td>
            <td>{review.evaluatedEvidenceIds.includes(id) ? 'Yes' : review.omittedEvidenceIds.includes(id) ? 'Awaiting' : prior ? 'Earlier review' : 'No'}</td>
            <td>{review.appliedEvidenceIds.includes(id) ? 'Original report' : prior ? 'Prior assessment' : 'No'}</td></tr>;
        })}</tbody>
      </table></div> : <p className="field-hint">No external experiment reports were part of this review.</p>}
    </details>
  </section>;
}

function ExperimentSpecification({ experiment, detail }: { experiment: CampaignExperiment; detail: CampaignDetail }) {
  const [copied, setCopied] = useState(false), [error, setError] = useState('');
  const hypothesis = detail.lifecycle?.hypotheses.find(item => item.id === experiment.hypothesisId);
  const prior = detail.lifecycle?.experiments.find(item => item.id === experiment.priorExperimentId);
  const reports = detail.lifecycle?.results?.filter(item => item.experimentId === experiment.id) || [];
  const sections = [
    ['Question', experiment.question], ['Hypothesis', hypothesis?.statement], ['Setup', experiment.setup], ['Procedure', experiment.procedure],
    ['Measurements to collect', experiment.measurements], ['Success criteria', experiment.successCriteria], ['Failure criteria', experiment.failureCriteria],
    ['Limitations', experiment.limitations], ['Why repeat an earlier experiment', experiment.repeatReason],
  ];
  async function copy() {
    try { await copyText(`# ${experiment.title}\n\nExperiment reference: ${experiment.id}\n${sections.filter(([, text]) => text).map(([title, text]) => `\n## ${title}\n\n${text}\n`).join('')}${experiment.requiredArtifacts.length ? `\n## Required artifacts\n\n${experiment.requiredArtifacts.map(item => `- ${item}`).join('\n')}` : ''}`); setCopied(true); setError(''); }
    catch (reason) { setError(errorMessage(reason)); }
  }
  return <details className="campaign-experiment-specification" data-experiment-id={experiment.id}>
    <summary><FlaskConical size={17}/><span><strong>{experiment.title}</strong><small>{humanize(experiment.status)}{reports.length > 0 ? ` · ${reports.length} submitted report${reports.length === 1 ? '' : 's'}` : ''}</small></span><ChevronDown size={15}/></summary>
    <div className="campaign-experiment-body">{sections.filter(([, text]) => text).map(([title, text]) => <section key={title}><h5>{title}</h5><p>{text}</p></section>)}
      {prior && <p className="field-hint">Earlier experiment: {prior.title}</p>}
      {!!experiment.requiredArtifacts.length && <section><h5>Required artifacts</h5><ul>{experiment.requiredArtifacts.map((artifact, index) => <li key={index}>{artifact}</li>)}</ul></section>}
      {reports.length > 0 && <section className="campaign-experiment-reports"><h5>Submitted results and Atlas’s assessment</h5>{reports.map(report => {
        const receipt = detail.evidenceReceipts?.find(item => item.id === report.receiptId);
        return <article key={report.id} data-experiment-result-id={report.id}>
          <div className="campaign-report-heading"><strong>Agent-reported outcome: {humanize(report.claimedOutcome)}</strong><span className="outline-pill">Unverified report</span></div>
          <p>{report.observedOutcome}</p>
          {report.codeRevision && <p className="field-hint">Code revision: {report.codeRevision}</p>}
          {report.limitations && <p className="field-hint">Reported limitations: {report.limitations}</p>}
          {!!report.artifactUrls.length && <ul>{report.artifactUrls.map((url, index) => <li key={index}>{safeUrl(url) ? <a href={safeUrl(url)} target="_blank" rel="noopener noreferrer">{url}</a> : <span>{url}</span>}</li>)}</ul>}
          <p className="field-hint">Received <time dateTime={report.receivedAt}>{serverDate(report.receivedAt).toLocaleString()}</time>. Artifact links are supplied pointers.</p>
          <div className="campaign-report-assessment"><strong>Atlas’s assessment</strong>{receipt?.assessment ? <p>{receipt.assessment}</p> : <p>{receipt?.status === 'accepted' ? 'Accepted as evidence; awaiting evaluation against the experiment criteria.' : receipt?.status === 'received' ? 'Received; awaiting acceptance before evaluation.' : 'No evaluation has been recorded for this report.'}</p>}{receipt?.status === 'applied' && <p className="field-hint">This report informed a subsequent research decision.</p>}</div>
        </article>;
      })}</section>}
      <button className="button secondary small" onClick={() => void copy()}>{copied ? <Check size={14}/> : <Copy size={14}/>} {copied ? 'Experiment copied' : 'Copy experiment brief'}</button>
      {error && <p className="inline-error" role="alert">{error}</p>}
    </div>
  </details>;
}

export function CampaignLifecycleDetails({ detail, readOnly, onChanged, onSelect }: { detail: CampaignDetail; readOnly: boolean; onChanged: (detail: CampaignDetail) => void; onSelect: (nodeId: string, evidence?: boolean) => void }) {
  const [editing, setEditing] = useState(false), [title, setTitle] = useState(''), [question, setQuestion] = useState(''), [criteria, setCriteria] = useState('');
  const [busy, setBusy] = useState(false), [error, setError] = useState('');
  const lifecycle = detail.lifecycle;
  if (!lifecycle) return null;
  async function saveMilestone() {
    setBusy(true); setError('');
    try { onChanged(await campaignsApi.milestone(detail.campaign, { title, question, successCriteria: criteria })); setEditing(false); }
    catch (reason) { setError(errorMessage(reason)); }
    finally { setBusy(false); }
  }
  return <section className="campaign-lifecycle-details" aria-label="Research milestones and experiments">
    {!!lifecycle.experiments.length && <section><h4>Testable experiments</h4><div className="campaign-experiment-list">{lifecycle.experiments.map(experiment => <ExperimentSpecification key={experiment.id} experiment={experiment} detail={detail}/>)}</div></section>}
    {!!lifecycle.hypotheses.length && <details className="campaign-lifecycle-disclosure"><summary>Hypotheses and their evidence · {lifecycle.hypotheses.length}<ChevronDown size={15}/></summary><div className="campaign-hypotheses">{lifecycle.hypotheses.map(hypothesis => <article key={hypothesis.id}><div><h5>{hypothesis.title}</h5><span className="outline-pill">{humanize(hypothesis.status)}</span></div><p>{hypothesis.statement}</p>{hypothesis.limitations && <p className="field-hint">{hypothesis.limitations}</p>}{!!hypothesis.evidenceReceiptIds.length && <EvidenceReferences title="Related experiment evidence" ids={hypothesis.evidenceReceiptIds} receipts={detail.evidenceReceipts || []} onSelect={onSelect} empty=""/>}</article>)}</div></details>}
    <details className="campaign-lifecycle-disclosure"><summary>Milestones and research decisions<ChevronDown size={15}/></summary>
      {!!lifecycle.milestones.length && <ol className="campaign-milestone-history">{lifecycle.milestones.map(milestone => <li key={milestone.id}><div><strong>{milestone.title}</strong><span className="outline-pill">{milestone.id === lifecycle.currentMilestoneId ? 'Current' : humanize(milestone.status)}</span></div><p>{milestone.question}</p>{milestone.successCriteria && <p className="field-hint">Success: {milestone.successCriteria}</p>}{milestone.outcomeSummary && <p>{milestone.outcomeSummary}</p>}</li>)}</ol>}
      {!!lifecycle.decisions.length && <details className="campaign-decision-history"><summary>Why the research changed direction</summary><ol>{lifecycle.decisions.map(decision => <li key={decision.id}><strong>{actionLabels[decision.action] || humanize(decision.action)}</strong><time dateTime={decision.createdAt}>{serverDate(decision.createdAt).toLocaleString()}</time><p>{decision.rationale}</p></li>)}</ol></details>}
      {!editing ? <button className="button secondary small" disabled={readOnly} onClick={() => { setEditing(true); setError(''); }}><Target size={14}/>Set the next milestone</button> : <form className="campaign-milestone-form" onSubmit={event => { event.preventDefault(); void saveMilestone(); }}><label>Milestone title<input aria-label="Milestone title" value={title} disabled={busy} onChange={event => setTitle(event.target.value)}/></label><label>Question this milestone should resolve<textarea aria-label="Milestone question" value={question} rows={3} disabled={busy} onChange={event => setQuestion(event.target.value)}/></label><label>Observable success criteria<textarea aria-label="Milestone success criteria" value={criteria} rows={3} disabled={busy} onChange={event => setCriteria(event.target.value)}/></label><p className="field-hint">Keeps the original objective, approved areas, and completed research. Atlas will reassess what this milestone needs.</p><div><button className="button primary small" disabled={busy || !title.trim() || !question.trim() || !criteria.trim()}>{busy && <LoaderCircle size={14} className="spin"/>}Save milestone and reassess</button><button type="button" className="button subtle-button small" disabled={busy} onClick={() => setEditing(false)}>Cancel</button></div></form>}
      {error && <p className="inline-error" role="alert">{error}</p>}
    </details>
  </section>;
}
