import React from 'react';
import ReactDOM from 'react-dom/client';
import App from './App';
import SpecialistPreview from './SpecialistPreview';
import './styles.css';
import './neutral.css';
import './layout.css';
import './workflow.css';
import './conversations.css';
import './campaigns.css';
import './knowledge-inspection.css';
import './adaptive-context.css';
import './simplified-experience.css';
import './discovery.css';
import './specialists.css';
import { applyTheme, readTheme } from './theme';
applyTheme(readTheme());
window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => { if (readTheme() === 'system') applyTheme('system'); });
// Use the OAuth callback host consistently; cookies do not cross localhost/127.0.0.1.
if (window.location.hostname === 'localhost') {
  const canonical = new URL(window.location.href);
  canonical.hostname = '127.0.0.1';
  window.location.replace(canonical.href);
}
ReactDOM.createRoot(document.getElementById('root')!).render(<React.StrictMode>{new URLSearchParams(window.location.search).has('specialists') ? <SpecialistPreview/> : <App/>}</React.StrictMode>);
