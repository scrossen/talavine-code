const instances = new Map();
export function initialize(root, id) {
    if (!root?.isConnected || instances.has(id)) return;
    const trigger = root.querySelector('button');
    const panel = root.querySelector('[popover]');
    const place = () => {
        if (!root.isConnected || !panel.matches(':popover-open')) return;
        const anchor = trigger.getBoundingClientRect();
        const gap = 8;
        const zoom = panel.currentCSSZoom || 1;
        panel.style.maxHeight = `${Math.max(80, window.innerHeight - gap * 2) / zoom}px`;
        const bounds = panel.getBoundingClientRect();
        panel.style.left = `${Math.max(gap, Math.min(anchor.right - bounds.width, window.innerWidth - bounds.width - gap)) / zoom}px`;
        panel.style.top = `${Math.max(gap, anchor.top - bounds.height - gap) / zoom}px`;
    };
    const toggle = () => {
        if (!root.isConnected) return;
        trigger.setAttribute('aria-expanded', String(panel.matches(':popover-open')));
        place();
    };
    const close = event => {
        if (!root.isConnected || !event.target.closest('[data-model-close]')) return;
        panel.hidePopover();
        trigger.focus({ preventScroll: true });
    };
    trigger.setAttribute('aria-controls', panel.id);
    toggle();
    const observer = new ResizeObserver(place);
    observer.observe(panel);
    panel.addEventListener('toggle', toggle);
    panel.addEventListener('click', close);
    window.addEventListener('resize', place);
    window.addEventListener('scroll', place, true);
    instances.set(id, () => {
        observer.disconnect();
        panel.removeEventListener('toggle', toggle);
        panel.removeEventListener('click', close);
        window.removeEventListener('resize', place);
        window.removeEventListener('scroll', place, true);
    });
}
export function dispose(id) { instances.get(id)?.(); instances.delete(id); }
export function close(root) {
    if (root?.isConnected) root.querySelector('[popover]')?.hidePopover();
}
export function open(root) {
    if (!root?.isConnected) return;
    const panel = root.querySelector('[popover]');
    panel.querySelector('details').open = true;
    panel.showPopover();
    panel.querySelector('select, input, button:not([data-model-close])')?.focus();
}
