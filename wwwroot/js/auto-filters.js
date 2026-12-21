(() => {
    const formSelector = 'form[data-auto-filter]';
    const textSelector = 'input[type="text"], input[type="search"], input:not([type])';
    const delay = 650;
    const timers = new WeakMap();
    const focusKey = 'pmt-auto-filter-focus';

    function stop(form) {
        clearTimeout(timers.get(form));
        timers.delete(form);
    }

    function queue(field, wait) {
        const form = field.form;
        if (!form?.matches(formSelector) || form.method.toLowerCase() !== 'get' ||
            field.disabled || !field.name) return;

        stop(form);
        timers.set(form, setTimeout(() => {
            timers.delete(form);
            if (!form.isConnected || !form.checkValidity()) return;
            if (field.matches(textSelector) && document.activeElement === field) {
                try {
                    sessionStorage.setItem(focusKey, JSON.stringify({
                        path: new URL(form.action, location.href).pathname.toLowerCase(),
                        id: field.dataset.filterFocus || field.id,
                        time: Date.now()
                    }));
                } catch { /* Filtering also works without browser storage. */ }
            }
            form.requestSubmit();
        }, wait));
    }

    document.addEventListener('input', event => {
        if (!event.isComposing && event.target.matches?.(textSelector)) queue(event.target, delay);
    });
    document.addEventListener('compositionstart', event => {
        if (event.target.form?.matches(formSelector)) stop(event.target.form);
    });
    document.addEventListener('compositionend', event => {
        if (event.target.matches?.(textSelector)) queue(event.target, delay);
    });
    document.addEventListener('change', event => {
        const field = event.target;
        if (!field.form?.matches(formSelector) ||
            !field.matches('select, input[type="date"], input[type="checkbox"], input[type="radio"]')) return;
        const dependent = field.dataset.filterReset && field.form.elements.namedItem(field.dataset.filterReset);
        if (dependent) dependent.value = '';
        queue(field, 0);
    });
    document.addEventListener('submit', event => {
        if (event.target.matches(formSelector)) stop(event.target);
    }, true);
    // A regular link or action should take precedence over a queued search.
    document.addEventListener('click', event => {
        if (event.target.closest('a[href], button, input[type="submit"]'))
            document.querySelectorAll(formSelector).forEach(stop);
    }, true);

    try {
        const focus = JSON.parse(sessionStorage.getItem(focusKey) || 'null');
        sessionStorage.removeItem(focusKey);
        if (focus?.path === location.pathname.toLowerCase() && Date.now() - focus.time < 15000) {
            const field = document.getElementById(focus.id);
            if (field?.matches(textSelector)) {
                field.focus({ preventScroll: true });
                field.setSelectionRange(field.value.length, field.value.length);
            }
        }
    } catch { /* Keep the initial focus if the browser cannot restore it. */ }
})();
