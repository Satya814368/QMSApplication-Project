// Search each section independently so Bench and assigned employees stay separate.
(() => {
    for (const section of document.querySelectorAll('[data-mt-section]')) {
        const toolbar = section.querySelector('[data-mt-filters]');
        if (!toolbar) continue;
        const search = toolbar.querySelector('[data-mt-query]');
        const department = toolbar.querySelector('[data-mt-department]');
        const reset = toolbar.querySelector('[data-mt-reset]');
        const count = toolbar.querySelector('[data-mt-count]');
        const empty = section.querySelector('[data-mt-empty]');
        const rows = Array.from(section.querySelectorAll('[data-mt-member]'), row => ({
            row,
            text: Array.from(row.querySelectorAll('[data-mt-search]'), node => node.textContent)
                .join(' ').toLowerCase()
        }));

        function filter() {
            const words = search.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
            let visible = 0;
            for (const row of rows) {
                const matches = words.every(word => row.text.includes(word)) && (!department || !department.value || row.row.dataset.department === department.value);
                row.row.hidden = !matches;
                if (matches) visible++;
            }
            empty.hidden = visible > 0;
            count.textContent = `Showing ${visible} of ${rows.length} members`;
        }

        search.addEventListener('input', filter);
        department?.addEventListener('change', filter);
        reset.addEventListener('click', () => {
            search.value = '';
            if (department) department.value = '';
            filter();
            search.focus();
        });
        filter();
        toolbar.hidden = false;
    }
})();

// Open the selected department's native modal editor.
for (const button of document.querySelectorAll('[data-mt-open]')) {
    const dialog = document.getElementById(button.dataset.mtOpen);
    if (!(dialog instanceof HTMLDialogElement)) continue;
    button.addEventListener('click', () => dialog.showModal());
    dialog.querySelector('[data-mt-close]')?.addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => button.focus());
}
