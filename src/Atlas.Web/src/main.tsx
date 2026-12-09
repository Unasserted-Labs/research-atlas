import React from 'react';
import ReactDOM from 'react-dom/client';
import App from './App';
import './styles.css';
// Use the OAuth callback host consistently; cookies do not cross localhost/127.0.0.1.
if (window.location.hostname === 'localhost') {
  const canonical = new URL(window.location.href);
  canonical.hostname = '127.0.0.1';
  window.location.replace(canonical.href);
}
ReactDOM.createRoot(document.getElementById('root')!).render(<React.StrictMode><App/></React.StrictMode>);
