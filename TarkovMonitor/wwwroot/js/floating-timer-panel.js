window.floatingTimerPanel = (() => {
    const initializedElements = new WeakSet();
    let panelId;

    function clamp(element, left, top) {
        const maximumLeft = Math.max(0, window.innerWidth - element.offsetWidth);
        const minimumTop = document.querySelector(".window-app-bar")?.getBoundingClientRect().bottom ?? 0;
        const maximumTop = Math.max(minimumTop, window.innerHeight - element.offsetHeight);

        return {
            left: Math.min(Math.max(0, left), maximumLeft),
            top: Math.min(Math.max(minimumTop, top), maximumTop)
        };
    }

    function applyPosition(element, position) {
        const bounded = clamp(element, position.left, position.top);
        element.style.left = `${bounded.left}px`;
        element.style.top = `${bounded.top}px`;
        element.style.right = "auto";
        element.style.bottom = "auto";
    }

    function keepInViewport(element) {
        if (!element.style.left || element.style.left === "auto") return;
        const { left, top } = element.getBoundingClientRect();
        const bounded = clamp(element, left, top);
        if (bounded.left !== left || bounded.top !== top) applyPosition(element, bounded);
    }

    function initialize(elementId) {
        const element = document.getElementById(elementId);
        if (!element) return;

        panelId = elementId;
        keepInViewport(element);
        if (initializedElements.has(element)) return;

        const handle = element.querySelector(".floating-timer-panel__handle");
        if (!handle) return;

        initializedElements.add(element);
        handle.addEventListener("pointerdown", event => {
            if (!event.isPrimary || event.button !== 0 || event.target.closest("button")) return;

            const rectangle = element.getBoundingClientRect();
            const offsetX = event.clientX - rectangle.left;
            const offsetY = event.clientY - rectangle.top;
            handle.setPointerCapture(event.pointerId);

            const move = moveEvent => {
                applyPosition(element, {
                    left: moveEvent.clientX - offsetX,
                    top: moveEvent.clientY - offsetY
                });
            };

            handle.addEventListener("pointermove", move);
            handle.addEventListener("lostpointercapture", () => handle.removeEventListener("pointermove", move), { once: true });
        });
    }

    function reset(elementId) {
        const element = document.getElementById(elementId);
        if (!element) return;

        element.style.removeProperty("left");
        element.style.removeProperty("top");
        element.style.removeProperty("right");
        element.style.removeProperty("bottom");
    }

    window.addEventListener("resize", () => {
        const element = panelId && document.getElementById(panelId);
        if (element) keepInViewport(element);
    });

    return { initialize, reset };
})();
