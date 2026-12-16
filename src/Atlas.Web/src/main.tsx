import React from 'react';
import ReactDOM from 'react-dom/client';
import Projects from './Projects';
import './styles.css';
import { applyTheme, readTheme } from './theme';
applyTheme(readTheme());
window.matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => { if (readTheme() === 'system') applyTheme('system'); });
ReactDOM.createRoot(document.getElementById('root')!).render(<React.StrictMode><Projects/></React.StrictMode>);
