(() => {
    const byId = id => document.getElementById(id);
    const timeMinutes = value => {
        if (!/^\d{2}:\d{2}$/.test(value)) return NaN;
        const [hours, minutes] = value.split(':').map(Number);
        return hours * 60 + minutes;
    };
    const applyRemarks = (input, star, needed) => {
        input.required = needed;
        star.hidden = !needed;
        input.setCustomValidity(needed && input.value && !input.value.trim()
            ? 'Enter remarks for entries over 2 hours.' : '');
    };
    const wireForm = (form, sync) => {
        form.addEventListener('input', sync);
        form.addEventListener('change', sync);
        window.addEventListener('pageshow', sync);
        sync();
    };

    const form = byId('personal-entry');
    if (form) {
        const category = byId('category');
        const description = byId('description');
        const picker = byId('ts-task-picker');
        const choice = byId('task-choice');
        const hours = byId('hours');
        const minutes = byId('minutes');
        const start = byId('ts-start');
        const end = byId('ts-end');
        const remarks = byId('remarks');
        const star = byId('remarks-star');
        const toggle = byId('ts-task-toggle');
        const menu = byId('ts-task-menu');
        let pickedDescription = '';
        if (toggle && choice && menu) {
            menu.addEventListener('click', event => {
                const item = event.target.closest('[data-task-key]');
                if (!item || picker.hidden) return;
                pickedDescription = item.textContent.trim();
                description.value = pickedDescription;
                choice.value = item.dataset.taskKey;
                window.bootstrap?.Dropdown.getInstance(toggle)?.hide();
                description.focus();
            });
            description.addEventListener('input', () => {
                if (choice.value && pickedDescription !== description.value) choice.value = '';
            });
        }
        wireForm(form, () => {
            const selected = category.selectedOptions[0];
            const leave = selected?.dataset.leave === 'true';
            const work = !leave && (!category.value || selected?.dataset.kind === 'Task');
            const timed = !leave && !work;
            for (const field of [hours, minutes]) field.disabled = field.parentElement.hidden = !work;
            for (const field of [start, end]) field.disabled = field.parentElement.hidden = !timed;
            if (picker && choice) {
                const showPicker = work && !!window.bootstrap?.Dropdown;
                if (!showPicker && toggle) window.bootstrap?.Dropdown.getInstance(toggle)?.hide();
                picker.hidden = !showPicker;
                description.parentElement.classList.toggle('has-task-picker', showPicker);
                choice.disabled = !work;
                if (!work) choice.value = '';
            }

            const duration = work ? Number(hours.value) * 60 + Number(minutes.value)
                : timed ? timeMinutes(end.value) - timeMinutes(start.value) : 0;
            applyRemarks(remarks, star, duration > 120);
        });
    }

    const group = byId('group-entry');
    if (group) {
        const start = byId('bulk-start');
        const end = byId('bulk-end');
        const remarks = byId('bulk-remarks');
        const star = byId('bulk-remarks-star');
        wireForm(group, () => applyRemarks(remarks, star, timeMinutes(end.value) - timeMinutes(start.value) > 120));
    }

    document.querySelectorAll('[data-ts-filter]').forEach(filter => {
        const sync = () => {
            document.querySelectorAll('tr[data-ts-list]').forEach(row => {
                if (row.dataset.tsList !== filter.dataset.tsFilter) return;
                row.hidden = !!filter.value && row.dataset.kind !== filter.value;
            });
        };
        filter.addEventListener('change', sync);
        window.addEventListener('pageshow', sync);
        sync();
    });

    document.querySelectorAll('[data-confirm-draft-delete]').forEach(form => {
        form.addEventListener('submit', event => {
            if (!window.confirm('Delete this draft timesheet?')) event.preventDefault();
        });
    });
})();
