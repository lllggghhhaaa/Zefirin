// Before anything is shown, so that the page doesn't flash in the other theme. WaxUI takes over once it has loaded.
(() => {
    let theme;
    try { theme = localStorage.getItem('theme')?.toLowerCase(); } catch { /* Nothing is stored for this site. */ }
    if (theme !== 'light' && theme !== 'dark') theme = matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
    document.documentElement.classList.add('theme-' + theme);
})();
