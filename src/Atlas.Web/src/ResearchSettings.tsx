import type { GlobalSettings } from './settingsApi';

type SettingsProps = { value: GlobalSettings; onChange: (value: GlobalSettings) => void };

export function ResearchProgressSettings({ value, onChange }: SettingsProps) {
  return <div className="research-progress-settings">
    <label className="settings-toggle"><input type="checkbox" checked={value.conversation?.webSearch ?? true} onChange={event => onChange({ ...value, conversation: { ...value.conversation, webSearch: event.target.checked } })}/><span><strong>Allow web lookups in conversations</strong><small>Atlas can look up sources while answering a question. Ideas stay with the conversation until you save evidence or explicitly investigate them.</small></span></label>
    <label className="settings-toggle"><input type="checkbox" checked={value.research.stopOnNoProgress ?? true} onChange={event => onChange({ ...value, research: { ...value.research, stopOnNoProgress: event.target.checked } })}/><span><strong>Pause when research stops making progress</strong><small>Detect repeated work without new evidence or a meaningful change to the next decision. This is separate from a spending ceiling.</small></span></label>
    {(value.research.stopOnNoProgress ?? true) && <label className="progress-round-input">Rounds without new progress<input aria-label="Rounds without new progress" type="number" min={1} max={20} value={value.research.noProgressRoundLimit ?? 3} onChange={event => onChange({ ...value, research: { ...value.research, noProgressRoundLimit: Number(event.target.value) } })}/><span className="field-hint">Atlas explains the repeated work when it pauses. You can redirect or resume from the conversation.</span></label>}
  </div>;
}

const ceilings = [
  { key: 'maxModelCalls', enabled: 'enableModelCallLimit', label: 'Model requests per research', min: 3, max: 1000, hint: 'All planning, investigation, synthesis, and saved-evidence follow-ups.' },
  { key: 'maxResearchCalls', enabled: 'enableResearchCallLimit', label: 'Research requests per research', min: 1, max: 998, hint: 'Research-enabled model calls are included in the model-request total.' },
  { key: 'maxTasks', enabled: 'enableTaskLimit', label: 'Investigations per research', min: 1, max: 1000, hint: 'Distinct investigation tasks, not individual model calls.' },
  { key: 'maxDurationMinutes', enabled: 'enableDurationLimit', label: 'Active minutes per research', min: 1, max: 1440, hint: 'Active work time; waiting for your review does not use this allowance.' },
  { key: 'rootModelCallLimit', enabled: 'enableRootCallLimit', label: 'Requests per research root', min: 1, max: 1000000, hint: 'A shared ceiling across work drawing on the same research root.' },
] as const;

export function OptionalResearchCeilings({ value, onChange }: SettingsProps) {
  return <details className="global-advanced-settings">
    <summary>Optional research ceilings</summary>
    <p>Enable only the ceilings you want. Call limits measure requests, not tokens or currency. Approval governs new research directions; the progress detector governs repeated work.</p>
    <p className="field-hint">Your installation-wide ceilings are checked before the next model dispatch. Saving changes keeps paused research paused. Older saved settings retain their existing enabled ceilings until you change them.</p>
    <div className="research-ceiling-list">{ceilings.map(item => <div key={item.key} className="research-ceiling">
      <label className="settings-toggle"><input type="checkbox" aria-label={`Enable ${item.label.toLowerCase()}`} checked={value.research[item.enabled] ?? false} onChange={event => onChange({ ...value, research: { ...value.research, [item.enabled]: event.target.checked } })}/><span><strong>{item.label}</strong><small>{item.hint}</small></span></label>
      <label className="research-ceiling-value"><span className="sr-only">{item.label}</span><input aria-label={item.label} type="number" min={item.min} max={item.max} disabled={!value.research[item.enabled]} value={value.research[item.key]} onChange={event => onChange({ ...value, research: { ...value.research, [item.key]: Number(event.target.value) } })}/><span>{value.research[item.enabled] ? 'Ceiling enabled' : 'No global ceiling'}</span></label>
    </div>)}</div>
    <p className="field-hint">An existing research session may retain an explicitly requested smaller allowance. Resume from its chat to use the current global defaults.</p>
  </details>;
}
