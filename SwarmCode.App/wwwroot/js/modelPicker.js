const listeners = new Map();

export function initialize(element, id) {
    if (!element?.isConnected) return;
    const input = element.querySelector('input');
    if (!input) return;
    dispose(id);
    const handleKey = event => {
        if (['ArrowDown', 'ArrowUp', 'Enter', 'Escape'].includes(event.key)) event.preventDefault();
    };
    input.addEventListener('keydown', handleKey);
    listeners.set(id, () => input.removeEventListener('keydown', handleKey));
}

export function scrollActive(element) {
    if (!element?.isConnected) return;
    element.querySelector('.is-active')?.scrollIntoView({block: 'nearest'});
}

export function dispose(id) {
    listeners.get(id)?.();
    listeners.delete(id);
}
