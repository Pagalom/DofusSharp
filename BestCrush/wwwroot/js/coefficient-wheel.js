// WebView2 defaults document-level wheel handlers to passive. Keep the row
// under the pointer while Blazor handles the coefficient adjustment.
document.addEventListener("wheel", event => {
    if (!event.ctrlKey && (event.deltaY || (event.shiftKey && event.deltaX)) &&
        event.target instanceof Element && event.target.closest(".coefficient-wheel")) {
        event.preventDefault();
    }
}, { passive: false, capture: true });
