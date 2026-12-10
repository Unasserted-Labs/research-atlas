export type ThemeMode = 'light' | 'dark' | 'system';
export function readTheme(): ThemeMode {
  try { const value = localStorage.getItem('atlas.theme'); return value === 'light' || value === 'dark' ? value : 'system'; } catch { return 'system'; }
}
export function applyTheme(mode: ThemeMode) {
  const dark = mode === 'dark' || mode === 'system' && window.matchMedia('(prefers-color-scheme: dark)').matches;
  document.documentElement.dataset.theme = dark ? 'dark' : 'light';
  document.documentElement.style.colorScheme = dark ? 'dark' : 'light';
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', dark ? '#171717' : '#fafafa');
  try { localStorage.setItem('atlas.theme', mode); } catch { /* Theme still applies for this visit. */ }
}
