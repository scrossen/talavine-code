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
        const spaceAbove = Math.max(120, anchor.top - gap);
        const spaceBelow = Math.max(120, window.innerHeight - anchor.bottom - gap);
        const maxViewport = Math.max(120, window.innerHeight - gap * 2);

        panel.style.maxHeight = `${maxViewport / zoom}px`;
        const bounds = panel.getBoundingClientRect();
        const openAbove = spaceAbove >= bounds.height || spaceAbove >= spaceBelow;
        const chosenSpace = openAbove ? spaceAbove : spaceBelow;
        panel.style.maxHeight = `${Math.min(maxViewport, chosenSpace) / zoom}px`;

        const fitted = panel.getBoundingClientRect();
        const left = Math.max(gap, Math.min(anchor.right - fitted.width, window.innerWidth - fitted.width - gap));
        const top = openAbove
            ? Math.max(gap, anchor.top - fitted.height - gap)
            : Math.min(window.innerHeight - fitted.height - gap, anchor.bottom + gap);
        panel.style.left = `${left / zoom}px`;
        panel.style.top = `${Math.max(gap, top) / zoom}px`;
    };
    const toggle = () => {
        if (!root.isConnected) return;
        const isOpen = panel.matches(':popover-open');
        trigger.setAttribute('aria-expanded', String(isOpen));
        place();
        if (isOpen) {
            panel.querySelector('input[type=search], input[type=text]')?.focus({ preventScroll: true });
        }
    };
    const close = event => {
        if (!root.isConnected || !event.target.closest('[data-model-close]')) return;
        if (panel && panel.matches(':popover-open')) panel.hidePopover();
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
    const panel = root?.isConnected ? root.querySelector('[popover]') : null;
    if (panel && panel.matches(':popover-open')) panel.hidePopover();
}
export function open(root) {
    if (!root?.isConnected) return;
    const panel = root.querySelector('[popover]');
    const details = panel.querySelector('details');
    if (details) details.open = true;
    if (!panel.matches(':popover-open')) panel.showPopover();
    panel.querySelector('input[type=search], input[type=text], select, input, button:not([data-model-close])')?.focus();
}
