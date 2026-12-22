// Downloads a same-origin file through a hidden <a download> link instead of navigating to it, so
// the page isn't "left": no unsaved-changes warning, and the Blazor connection stays put.
export function download(url) {
    const link = document.createElement('a');
    link.href = url;
    link.download = '';
    link.style.display = 'none';
    document.body.appendChild(link);
    link.click();
    link.remove();
}
