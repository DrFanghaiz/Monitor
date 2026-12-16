// ---- Theme / density (persisted) ----
(function () {
    try {
        var t = localStorage.getItem('monitor.theme') || 'light';
        var d = localStorage.getItem('monitor.density') || 'comfortable';
        document.documentElement.setAttribute('data-theme', t);
        document.documentElement.setAttribute('data-density', d);
    } catch (e) { }
})();

function postHostTheme() {
    try {
        if (window.chrome && window.chrome.webview) {
            window.chrome.webview.postMessage({
                type: 'sentinel-theme',
                theme: document.documentElement.getAttribute('data-theme') || 'light'
            });
        }
    } catch (e) { }
}
postHostTheme();
window.addEventListener('DOMContentLoaded', postHostTheme);

window.monitorSetTheme = function (t) {
    document.documentElement.setAttribute('data-theme', t);
    try { localStorage.setItem('monitor.theme', t); } catch (e) { }
    window.dispatchEvent(new Event('monitor-theme'));
    postHostTheme();
};
window.monitorToggleTheme = function () {
    var cur = document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
    window.monitorSetTheme(cur);
    return cur;
};
window.monitorSetDensity = function (d) {
    document.documentElement.setAttribute('data-density', d);
    try { localStorage.setItem('monitor.density', d); } catch (e) { }
};
window.monitorToggleDensity = function () {
    var cur = document.documentElement.getAttribute('data-density') === 'compact' ? 'comfortable' : 'compact';
    window.monitorSetDensity(cur);
    return cur;
};

// 右下角缩放把手：拖动时把增量发给宿主窗口来调整大小（WebView 内实现，避开原生边框太窄）
(function initResizeGrip() {
    function bind() {
        var grip = document.querySelector('.window-resize-grip');
        if (!grip || grip.__bound) return;
        grip.__bound = true;
        grip.addEventListener('pointerdown', function (e) {
            if (e.button !== 0) return;
            e.preventDefault();
            try { grip.setPointerCapture(e.pointerId); } catch (_) { }
            var sx = e.screenX, sy = e.screenY;
            function move(ev) {
                var dx = ev.screenX - sx, dy = ev.screenY - sy;
                sx = ev.screenX; sy = ev.screenY;
                if (window.chrome && window.chrome.webview && (dx || dy)) {
                    window.chrome.webview.postMessage({ type: 'sentinel-resize', dx: dx, dy: dy });
                }
            }
            function up() {
                try { grip.releasePointerCapture(e.pointerId); } catch (_) { }
                window.removeEventListener('pointermove', move);
                window.removeEventListener('pointerup', up);
            }
            window.addEventListener('pointermove', move);
            window.addEventListener('pointerup', up);
        });
    }
    window.addEventListener('DOMContentLoaded', bind);
    bind();
})();
