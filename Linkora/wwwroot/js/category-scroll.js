(function () {
    'use strict';

    var MQ = window.matchMedia('(min-width: 1025px)');
    var body = document.querySelector('.category-body');
    if (!body) return;

    var zones = [body.querySelector('.category-left'), body.querySelector('.category-content')]
        .filter(Boolean);
    if (!zones.length) return;

    function applyMode() {
        body.classList.toggle('split-scroll', MQ.matches);
        if (!MQ.matches) zones.forEach(function (z) { z.scrollTop = 0; });
    }

    applyMode();
    if (typeof MQ.addEventListener === 'function') MQ.addEventListener('change', applyMode);
    else MQ.addListener(applyMode);

    function pinPoint() {
        var top = body.getBoundingClientRect().top + window.scrollY;
        var max = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
        return Math.min(Math.max(0, top), max);
    }

    function zoneOf(target) {
        for (var i = 0; i < zones.length; i++) if (zones[i].contains(target)) return zones[i];
        return null;
    }

    function innerScroller(target, zone) {
        var el = target;
        while (el && el !== zone && el !== document.body) {
            if (el.scrollHeight > el.clientHeight + 1) {
                var oy = window.getComputedStyle(el).overflowY;
                if (oy === 'auto' || oy === 'scroll') return el;
            }
            el = el.parentElement;
        }
        return null;
    }

    function deltaPx(e) {
        if (e.deltaMode === 1) return e.deltaY * 16;
        if (e.deltaMode === 2) return e.deltaY * window.innerHeight;
        return e.deltaY;
    }

    document.addEventListener('wheel', function (e) {
        if (!MQ.matches || e.ctrlKey || e.defaultPrevented) return;
        if (!body.classList.contains('split-scroll')) return;
        if (Math.abs(e.deltaY) <= Math.abs(e.deltaX)) return;

        var zone = zoneOf(e.target);
        if (!zone) return;
        if (e.target.closest && e.target.closest('#listingMap')) return;
        if (innerScroller(e.target, zone)) return;

        var delta = deltaPx(e);
        if (!delta) return;

        var y = window.scrollY;
        var pin = pinPoint();
        var step, rest;

        if (delta > 0 && y < pin - 1) {
            e.preventDefault();
            step = Math.min(delta, pin - y);
            window.scrollBy(0, step);
            rest = delta - step;
            if (rest > 0) zone.scrollTop += rest;
        } else if (delta < 0 && y > pin + 1) {
            e.preventDefault();
            step = Math.max(delta, pin - y);
            window.scrollBy(0, step);
            rest = delta - step;
            if (rest < 0) zone.scrollTop += rest;
        } else if (delta < 0 && y < pin - 1 && zone.scrollTop > 0) {
            e.preventDefault();
            step = Math.max(delta, -y);
            window.scrollBy(0, step);
            rest = delta - step;
            if (rest < 0) zone.scrollTop += rest;
        }
    }, { passive: false });
})();
