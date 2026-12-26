// Files dropped anywhere on the page go to the upload queue, which is opened for them.
export function watch(page) {
    const hasFiles = e => e.dataTransfer?.types.includes('Files');
    const queue = () => document.querySelector('[data-uploads] input[type=file]');
    const mark = on => document.body.classList.toggle('dropping', on);
    let leaving;

    const over = e => {
        if (!hasFiles(e) || document.querySelector('dialog[open]')) return;
        e.preventDefault();
        mark(true);
        // The browser repeats this event for as long as the files are over the page.
        clearTimeout(leaving);
        leaving = setTimeout(() => mark(false), 300);
    };

    const drop = async e => {
        mark(false);
        if (!hasFiles(e) || document.querySelector('dialog[open]')) return;
        if (e.target.closest?.('[data-uploads]')) return; // The queue takes these itself.
        e.preventDefault();
        const files = e.dataTransfer.files; // Only there until this function gives up control.
        const copy = new DataTransfer();
        for (const file of files) copy.items.add(file);
        await page.invokeMethodAsync('OpenUpload');
        // A new queue is there a moment before Blazor listens to it, which this property tells.
        for (let i = 0; i < 50 && queue()?._blazorInputFileNextFileId === undefined; i++) await new Promise(r => setTimeout(r, 20));
        const input = queue();
        if (!input) return;
        input.files = copy.files;
        input.dispatchEvent(new Event('change', { bubbles: true }));
    };

    document.addEventListener('dragover', over);
    document.addEventListener('drop', drop);
    return {
        stop() {
            clearTimeout(leaving);
            mark(false);
            document.removeEventListener('dragover', over);
            document.removeEventListener('drop', drop);
        }
    };
}
