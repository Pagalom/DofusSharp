export function attach(element) {
    const previous = document.activeElement;
    const keydown = event => {
        if (event.key !== 'Tab') return;
        const controls = Array.from(element.querySelectorAll('button:not(:disabled), select:not(:disabled), input:not(:disabled), [tabindex="0"]'))
            .filter(control => control.getClientRects().length);
        if (!controls.length) { event.preventDefault(); element.focus(); return; }
        const first = controls[0], last = controls[controls.length - 1];
        if (event.shiftKey && (document.activeElement === first || document.activeElement === element)) {
            event.preventDefault(); last.focus();
        } else if (!event.shiftKey && (document.activeElement === last || document.activeElement === element)) {
            event.preventDefault(); first.focus();
        }
    };
    element.addEventListener('keydown', keydown);
    element.focus({ preventScroll: true });
    return { dispose() {
        element.removeEventListener('keydown', keydown);
        if (previous?.isConnected) previous.focus({ preventScroll: true });
    }};
}
