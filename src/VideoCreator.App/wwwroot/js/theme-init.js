let saved;
try { saved = localStorage.getItem('vc.uiTheme'); } catch { }
document.documentElement.dataset.uiTheme = saved === 'light' || saved === 'dark'
  ? saved
  : matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
