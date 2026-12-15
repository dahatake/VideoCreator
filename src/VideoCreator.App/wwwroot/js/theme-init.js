const savedTheme = () => {
  let saved;
  try { saved = localStorage.getItem('vc.uiTheme'); } catch { }
  return saved === 'light' || saved === 'dark' ? saved : null;
};
const systemTheme = matchMedia('(prefers-color-scheme: dark)');
document.documentElement.dataset.uiTheme = savedTheme() ?? (systemTheme.matches ? 'dark' : 'light');
// Without a saved choice the app keeps following the OS while it is open (the header switch shows the new state).
systemTheme.addEventListener('change', event => {
  if (savedTheme()) return;
  const theme = event.matches ? 'dark' : 'light';
  document.documentElement.dataset.uiTheme = theme;
  document.getElementById('theme-toggle')?.setAttribute('aria-checked', String(theme === 'dark'));
});
