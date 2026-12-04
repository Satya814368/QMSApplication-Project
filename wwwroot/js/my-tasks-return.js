(() => {
    const hash = window.location.hash;
    if (!/^#task-\d+$/.test(hash)) return;
    const task = document.getElementById(hash.slice(1));
    if (!task || !task.classList.contains('mt-task')) return;
    task.classList.add('mt-returned');
    task.focus({ preventScroll: true });
    task.scrollIntoView({ block: 'start', behavior: 'instant' });
    window.setTimeout(() => task.classList.remove('mt-returned'), 5000);
})();
