import { BookOpen, ChevronDown, Clock3, FlaskConical, Gauge } from 'lucide-react';
import { serverDate } from './api';
import type { CampaignDetail, CampaignEvidenceReceipt } from './campaignsApi';

const purposeLabels: Record<string, string> = {
  planning: 'Planning', investigation: 'Investigator', investigator: 'Investigator',
  synthesis: 'Synthesis', evidenceLookup: 'Saved-evidence lookup', experimentEvaluation: 'Experiment evaluation', unknownLegacy: 'Earlier calls · purpose unknown',
};
const receiptLabels: Record<CampaignEvidenceReceipt['status'], string> = {
  received: 'Received · awaiting acceptance', accepted: 'Accepted · awaiting evaluation',
  evaluated: 'Evaluated', applied: 'Applied to the next decision', rejected: 'Rejected',
};
function count(value: number, noun: string) { return `${value.toLocaleString()} ${noun}${value === 1 ? '' : 's'}`; }

export function PendingEvidenceNotice({ detail }: { detail: CampaignDetail }) {
  const accepted = detail.evidenceReceipts?.filter(receipt => receipt.status === 'accepted') || [];
  const received = detail.evidenceReceipts?.filter(receipt => receipt.status === 'received') || [];
  if (!accepted.length && !received.length) return null;
  return <div className="campaign-evidence-notice" role="status">
    <FlaskConical size={19}/><div>
      {accepted.length > 0 && <p><strong>{count(accepted.length, 'accepted experiment')} awaiting evaluation.</strong> The report is saved; Atlas has not yet assessed what it changes.</p>}
      {received.length > 0 && <p>{count(received.length, 'experiment report')} received and awaiting acceptance.</p>}
      <p className="field-hint">Evidence handoff details below show which reports were received, accepted, evaluated, and applied.</p>
    </div>
  </div>;
}

export function CampaignAccounting({ detail, onSelect }: { detail: CampaignDetail; onSelect: (nodeId: string, evidence?: boolean) => void }) {
  const { campaign, accounting, evidenceReceipts = [] } = detail;
  const modelCalls = accounting?.modelCalls ?? campaign.modelCallsUsed;
  const researchCalls = accounting?.researchCalls ?? campaign.researchCallsUsed;
  return <section className="campaign-accounting" aria-label="Research usage and evidence">
    <div className="campaign-accounting-summary"><Gauge size={18}/><div>
      <p><strong>{count(modelCalls, 'model call')} total</strong><span> · {count(researchCalls, 'research-enabled call')} included</span></p>
      <p>{count(campaign.tasksCompleted, 'completed investigation')}{accounting && <> · {count(accounting.receivedExperiments, 'external experiment report')} received</>}</p>
    </div></div>
    <p className="field-hint">Research-enabled calls are part of the total, and can include investigator follow-ups. They are not a count of distinct investigations or web searches. External coding, benchmarks, and replays do not consume Atlas model calls.</p>
    <details className="campaign-accounting-details">
      <summary>Usage by purpose<ChevronDown size={15}/></summary>
      {accounting ? <>
        <div className="campaign-table-scroll"><table className="campaign-usage-table"><caption>Lifetime model calls for this research</caption><thead><tr><th scope="col">Purpose</th><th scope="col">Calls</th><th scope="col">Completed</th><th scope="col">Failed / stopped</th><th scope="col">Usage not fully reported</th></tr></thead><tbody>
          {accounting.byPurpose.map(row => <tr key={row.purpose}><th scope="row">{purposeLabels[row.purpose] || row.purpose}</th><td>{row.calls.toLocaleString()}</td><td>{row.completed.toLocaleString()}</td><td>{row.failed.toLocaleString()}</td><td>{row.incomplete.toLocaleString()}</td></tr>)}
        </tbody><tfoot><tr><th scope="row">Total</th><td>{modelCalls.toLocaleString()}</td><td colSpan={3}>Research-enabled: {researchCalls.toLocaleString()} included</td></tr></tfoot></table></div>
        <p className="field-hint">These lifetime counts come from saved call records, independent of the recent history window. Failed and interrupted attempts remain visible.</p>
        <p className="field-hint">“Usage not fully reported” counts calls missing token or search metadata, including completed calls. It is not an additional call total.</p>
        {accounting.unknownLegacyCalls > 0 && <p className="field-hint">{count(accounting.unknownLegacyCalls, 'earlier call')} predate detailed accounting. Their purpose and outcome cannot be reconstructed reliably.</p>}
        <dl className="campaign-token-report"><div><dt>Reported input tokens</dt><dd>{accounting.inputTokens?.toLocaleString() ?? 'Not reported'}</dd></div><div><dt>Reported output tokens</dt><dd>{accounting.outputTokens?.toLocaleString() ?? 'Not reported'}</dd></div><div><dt>Observed web searches</dt><dd>{accounting.observedSearchCalls?.toLocaleString() ?? 'Not reported'}</dd></div></dl>
        {!accounting.usageComplete && <p className="field-hint">Provider reporting is incomplete. Missing token or search data is not counted as zero.</p>}
        {accounting.recentInvocations.length > 0 && <details className="campaign-call-records"><summary>Recent model call records</summary><ol>{accounting.recentInvocations.map(call => <li key={call.id}><div><strong>{purposeLabels[call.purpose] || call.purpose}</strong><span>{call.outcome}{call.researchEnabled ? ' · research-enabled' : ''}</span></div><time dateTime={call.createdAt}>{serverDate(call.createdAt).toLocaleString()}</time>{call.operation && <p>{call.operation}</p>}<p className="campaign-call-provider">{call.provider && call.model ? <>Provider: {call.provider} · Model: <strong>{call.model}</strong></> : 'Provider and model were not recorded for this earlier call.'}</p></li>)}</ol><p className="field-hint">Showing {accounting.recentInvocations.length} recent records. The totals above cover the full research history, including calls made with earlier models.</p></details>}
      </> : <p className="field-hint">Detailed call accounting is unavailable for this saved research. The total above is retained; Atlas does not infer a purpose breakdown from recent events.</p>}
      {detail.policy && <details className="campaign-policy-summary"><summary>Current research allowance</summary><p className="field-hint">{detail.policy.source === 'global' ? 'Uses the global research policy.' : detail.policy.source === 'explicit' ? 'This research retains its explicitly requested allowance, subject to global owner ceilings.' : 'This saved research retains its earlier allowance.'} Operational settings are managed in global Settings.</p><dl>{([
        ['Model calls', detail.policy.enableModelCallLimit ? detail.policy.maxModelCalls : null],
        ['Research-enabled calls', detail.policy.enableResearchCallLimit ? detail.policy.maxResearchCalls : null],
        ['Investigation tasks', detail.policy.enableTaskLimit ? detail.policy.maxTasks : null],
        ['Active minutes', detail.policy.enableDurationLimit ? detail.policy.maxDurationMinutes : null],
      ] as const).map(([label, ceiling]) => <div key={label}><dt>{label}</dt><dd>{ceiling === null ? 'No ceiling' : ceiling.toLocaleString()}</dd></div>)}</dl><p className="field-hint">{detail.policy.stopOnNoProgress ? `Progress detector: pause after ${detail.policy.noProgressRoundLimit} rounds without new progress.` : 'Automatic pause for repeated work is disabled.'}</p></details>}
    </details>
    {evidenceReceipts.length > 0 && <details className="campaign-accounting-details campaign-evidence-handoff">
      <summary>Experiment handoff · {count(evidenceReceipts.length, 'report')}<ChevronDown size={15}/></summary>
      <p className="field-hint">Acceptance saves an unverified report. Evaluation records Atlas’s assessment. Application means the report informed the next research decision.</p>
      <ol>{evidenceReceipts.map(receipt => <li key={receipt.id} data-receipt-status={receipt.status}><div className="campaign-receipt-heading"><strong>{receipt.title}</strong><span className="outline-pill">{receiptLabels[receipt.status]}</span></div>
        <div className="campaign-receipt-times">{([['Received', receipt.receivedAt], ['Accepted', receipt.acceptedAt], ['Evaluated', receipt.evaluatedAt], ['Applied', receipt.appliedAt], ['Rejected', receipt.rejectedAt]] as const).map(([label, date]) => date && <span key={label}><Clock3 size={13}/>{label} <time dateTime={date}>{serverDate(date).toLocaleString()}</time></span>)}</div>
        {receipt.assessment && <p>{receipt.assessment}</p>}
        {receipt.findingId && <button className="text-button" onClick={() => onSelect(receipt.nodeId, true)}><BookOpen size={14}/>Open saved experiment</button>}
      </li>)}</ol>
    </details>}
  </section>;
}
