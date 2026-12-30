(function (window) {
    'use strict';

    const configs = new WeakMap();
    const LOG_MAX_STOPS = 600;
    let drag = null;

    function parseNumber(value) {
        if (value === null || value === undefined) return NaN;
        const str = String(value).trim().replace(',', '.');
        return str === '' ? NaN : Number(str);
    }

    function niceStep(raw, base) {
        if (!(raw > 0)) return base > 0 ? base : 1;
        const pow = Math.pow(10, Math.floor(Math.log10(raw)));
        const norm = raw / pow;
        const nice = norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 5 ? 5 : 10;
        let step = nice * pow;
        if (base > 0) step = Math.max(base, Math.ceil(step / base) * base);
        return step;
    }

    function format(value, step) {
        const decimals = step < 1 ? Math.min(6, Math.ceil(-Math.log10(step))) : 0;
        return Number(value.toFixed(decimals)).toString();
    }

    // Step grows with the price decade: 0.1 (<10), 1 (10..99), 10 (100..999), 100, 1000, ...
    function logStepFor(value) {
        const base = Math.max(1, value);
        return Math.pow(10, Math.floor(Math.log10(base)) - 1);
    }

    function buildLogStops(min, max) {
        let factor = 1;
        for (;;) {
            const stops = [min];
            let v = min;
            let guard = 0;
            while (v < max && guard++ <= LOG_MAX_STOPS) {
                const step = logStepFor(v) * factor;
                v = Math.min(max, Number((Math.round((v + step) / step) * step).toFixed(6)));
                if (v <= stops[stops.length - 1]) v = max;
                stops.push(v);
            }
            if (stops.length <= LOG_MAX_STOPS || factor >= 1000) return stops;
            factor *= 2;
        }
    }

    function nearestStopIndex(stops, value) {
        let lo = 0, hi = stops.length - 1;
        while (lo < hi) {
            const mid = (lo + hi) >> 1;
            if (stops[mid] < value) lo = mid + 1;
            else hi = mid;
        }
        if (lo > 0 && Math.abs(stops[lo - 1] - value) <= Math.abs(stops[lo] - value)) return lo - 1;
        return lo;
    }

    function formatTick(value) {
        if (value >= 1000000) return (value / 1000000) + 'M';
        if (value >= 1000) return (value / 1000) + 'k';
        return String(value);
    }

    function displayStep(cfg, value) {
        return cfg.isLog ? logStepFor(Math.max(value, cfg.min)) : cfg.dragStep;
    }

    function getConfig(wrap) {
        const from = wrap.querySelector('.param-range-from');
        const to = wrap.querySelector('.param-range-to');
        if (!from || !to) return null;

        let min = parseNumber(wrap.dataset.min);
        if (!isFinite(min)) min = parseNumber(from.min);
        if (!isFinite(min)) min = 0;

        let max = parseNumber(wrap.dataset.max);
        if (!isFinite(max)) max = parseNumber(to.max);
        if (!isFinite(max) || max <= min) {
            const values = [parseNumber(from.value), parseNumber(to.value)].filter(isFinite);
            max = values.length ? Math.max(...values) * 2 : min + 100;
            max = Math.ceil(max / 10) * 10;
            if (max <= min) max = min + 100;
        }

        let step = parseNumber(wrap.dataset.step);
        if (!isFinite(step) || step <= 0) step = parseNumber(from.step);
        if (!isFinite(step) || step <= 0) step = parseNumber(to.step);
        if (!isFinite(step) || step <= 0) step = 1;

        const span = max - min;
        // Keep slider resolution practical even when the input step is tiny (e.g. 0.01 for price).
        const dragStep = span / step <= 240 ? step : niceStep(span / 200, step);
        const isLog = wrap.dataset.scale === 'log' && max > min;
        const stops = isLog ? buildLogStops(min, max) : null;

        return { wrap, from, to, min, max, step, dragStep, isLog, stops };
    }

    function snap(value, cfg) {
        const clamped = Math.min(cfg.max, Math.max(cfg.min, value));
        if (cfg.isLog) return cfg.stops[nearestStopIndex(cfg.stops, clamped)];
        let result = Math.round((clamped - cfg.min) / cfg.dragStep) * cfg.dragStep + cfg.min;
        result = Math.min(cfg.max, Math.max(cfg.min, result));
        return Number(result.toFixed(6));
    }

    function readValues(cfg) {
        const rawFrom = parseNumber(cfg.from.value);
        const rawTo = parseNumber(cfg.to.value);
        const hasFrom = isFinite(rawFrom);
        const hasTo = isFinite(rawTo);

        let fromVal = hasFrom ? snap(rawFrom, cfg) : cfg.min;
        let toVal = hasTo ? snap(rawTo, cfg) : cfg.max;

        if (fromVal > toVal) {
            if (hasTo && !hasFrom) fromVal = toVal;
            else toVal = fromVal;
        }
        return { fromVal, toVal };
    }

    function percent(value, cfg) {
        const clamped = Math.min(cfg.max, Math.max(cfg.min, value));
        if (cfg.isLog) {
            const stops = cfg.stops;
            let lo = 0, hi = stops.length - 1;
            while (lo < hi) {
                const mid = Math.ceil((lo + hi) / 2);
                if (stops[mid] <= clamped) lo = mid;
                else hi = mid - 1;
            }
            const next = Math.min(stops.length - 1, lo + 1);
            const frac = stops[next] > stops[lo] ? (clamped - stops[lo]) / (stops[next] - stops[lo]) : 0;
            return ((lo + frac) / (stops.length - 1)) * 100;
        }
        return ((clamped - cfg.min) / (cfg.max - cfg.min)) * 100;
    }

    function buildTicksHtml(cfg) {
        const ticks = [cfg.min];
        for (let d = 10; d < cfg.max; d *= 10) {
            if (d > cfg.min) ticks.push(d);
        }
        ticks.push(cfg.max);
        return '<div class="dual-range-ticks">' + ticks.map(t =>
            '<span class="dual-range-tick" style="left:' + percent(t, cfg).toFixed(2) + '%">' + formatTick(t) + '</span>'
        ).join('') + '</div>';
    }

    function render(cfg) {
        const slider = cfg.wrap.querySelector('.dual-range');
        if (!slider) return;

        const { fromVal, toVal } = readValues(cfg);
        const fromPct = percent(fromVal, cfg);
        const toPct = percent(toVal, cfg);
        const fromThumb = slider.querySelector('.dual-range-thumb-from');
        const toThumb = slider.querySelector('.dual-range-thumb-to');

        slider.style.setProperty('--from-pct', fromPct + '%');
        slider.style.setProperty('--to-pct', toPct + '%');

        [[fromThumb, fromVal], [toThumb, toVal]].forEach(([thumb, value]) => {
            const text = format(value, displayStep(cfg, value));
            thumb.setAttribute('aria-valuemin', format(cfg.min, displayStep(cfg, cfg.min)));
            thumb.setAttribute('aria-valuemax', format(cfg.max, displayStep(cfg, cfg.max)));
            thumb.setAttribute('aria-valuenow', text);
            thumb.setAttribute('aria-valuetext', text);
            const bubble = thumb.querySelector('.dual-range-bubble');
            if (bubble) bubble.textContent = text;
        });
    }

    function applyValue(cfg, side, value, fireChange) {
        const current = readValues(cfg);
        let fromVal = side === 'from' ? snap(value, cfg) : current.fromVal;
        let toVal = side === 'to' ? snap(value, cfg) : current.toVal;

        if (side === 'from') fromVal = Math.min(fromVal, toVal);
        else toVal = Math.max(toVal, fromVal);

        cfg.from.value = format(fromVal, displayStep(cfg, fromVal));
        cfg.to.value = format(toVal, displayStep(cfg, toVal));
        render(cfg);

        if (fireChange) {
            cfg.from.dispatchEvent(new Event('change', { bubbles: true }));
            cfg.to.dispatchEvent(new Event('change', { bubbles: true }));
        }
    }

    function valueFromX(clientX, trackRect, cfg) {
        const ratio = Math.min(1, Math.max(0, (clientX - trackRect.left) / trackRect.width));
        if (cfg.isLog) {
            const idx = Math.round(ratio * (cfg.stops.length - 1));
            return cfg.stops[idx];
        }
        return cfg.min + ratio * (cfg.max - cfg.min);
    }

    function beginDrag(cfg, side, slider, ev, moveImmediately) {
        ev.preventDefault();
        const track = slider.querySelector('.dual-range-track');
        if (!track) return;

        const thumb = slider.querySelector('.dual-range-thumb-' + side);
        if (thumb && ev.pointerId !== undefined && thumb.setPointerCapture) {
            try { thumb.setPointerCapture(ev.pointerId); } catch (_) { /* ignore */ }
        }

        drag = { cfg, side, slider, track, pointerId: ev.pointerId };
        slider.classList.add('dual-range-active', 'dual-range-active-' + side);
        if (moveImmediately) {
            applyValue(cfg, side, valueFromX(ev.clientX, track.getBoundingClientRect(), cfg), false);
        } else {
            render(cfg);
        }
    }

    function endDrag() {
        if (!drag) return;
        const { cfg, slider } = drag;
        slider.classList.remove('dual-range-active', 'dual-range-active-from', 'dual-range-active-to');
        applyValue(cfg, drag.side, readValues(cfg)[drag.side === 'from' ? 'fromVal' : 'toVal'], true);
        drag = null;
    }

    window.addEventListener('pointermove', function (ev) {
        if (!drag || (drag.pointerId !== undefined && ev.pointerId !== drag.pointerId)) return;
        ev.preventDefault();
        applyValue(drag.cfg, drag.side, valueFromX(ev.clientX, drag.track.getBoundingClientRect(), drag.cfg), false);
    }, { passive: false });

    window.addEventListener('pointerup', endDrag);
    window.addEventListener('pointercancel', endDrag);

    function handleKeydown(cfg, side, ev) {
        let target = null;
        const current = readValues(cfg);
        const value = side === 'from' ? current.fromVal : current.toVal;

        if (cfg.isLog) {
            const stops = cfg.stops;
            const idx = nearestStopIndex(stops, value);
            let next;
            switch (ev.key) {
                case 'ArrowLeft':
                case 'ArrowDown': next = idx - 1; break;
                case 'ArrowRight':
                case 'ArrowUp': next = idx + 1; break;
                case 'PageDown': next = idx - 10; break;
                case 'PageUp': next = idx + 10; break;
                case 'Home': next = 0; break;
                case 'End': next = stops.length - 1; break;
                default: return;
            }
            ev.preventDefault();
            applyValue(cfg, side, stops[Math.min(stops.length - 1, Math.max(0, next))], true);
            return;
        }

        switch (ev.key) {
            case 'ArrowLeft':
            case 'ArrowDown': target = value - cfg.dragStep; break;
            case 'ArrowRight':
            case 'ArrowUp': target = value + cfg.dragStep; break;
            case 'PageDown': target = value - cfg.dragStep * 10; break;
            case 'PageUp': target = value + cfg.dragStep * 10; break;
            case 'Home': target = cfg.min; break;
            case 'End': target = cfg.max; break;
            default: return;
        }
        ev.preventDefault();
        applyValue(cfg, side, target, true);
    }

    function init(root) {
        const scope = root || document;
        scope.querySelectorAll('.param-range').forEach(function (wrap) {
            if (configs.has(wrap)) return;
            const cfg = getConfig(wrap);
            if (!cfg) return;

            const slider = document.createElement('div');
            slider.className = cfg.isLog ? 'dual-range dual-range-with-ticks' : 'dual-range';
            slider.innerHTML =
                '<div class="dual-range-track"><div class="dual-range-fill"></div></div>' +
                '<button type="button" class="dual-range-thumb dual-range-thumb-from" role="slider">' +
                '<span class="dual-range-bubble"></span></button>' +
                '<button type="button" class="dual-range-thumb dual-range-thumb-to" role="slider">' +
                '<span class="dual-range-bubble"></span></button>' +
                (cfg.isLog ? buildTicksHtml(cfg) : '');

            const fromThumb = slider.querySelector('.dual-range-thumb-from');
            const toThumb = slider.querySelector('.dual-range-thumb-to');
            fromThumb.setAttribute('aria-label', cfg.from.getAttribute('placeholder') || 'From');
            toThumb.setAttribute('aria-label', cfg.to.getAttribute('placeholder') || 'To');
            wrap.appendChild(slider);
            configs.set(wrap, cfg);

            fromThumb.addEventListener('pointerdown', function (ev) { beginDrag(cfg, 'from', slider, ev, false); });
            toThumb.addEventListener('pointerdown', function (ev) { beginDrag(cfg, 'to', slider, ev, false); });
            fromThumb.addEventListener('keydown', function (ev) { handleKeydown(cfg, 'from', ev); });
            toThumb.addEventListener('keydown', function (ev) { handleKeydown(cfg, 'to', ev); });

            slider.querySelector('.dual-range-track').addEventListener('pointerdown', function (ev) {
                if (ev.target.closest('.dual-range-thumb')) return;
                const rect = this.getBoundingClientRect();
                const clicked = valueFromX(ev.clientX, rect, cfg);
                const { fromVal, toVal } = readValues(cfg);
                const side = Math.abs(clicked - fromVal) <= Math.abs(clicked - toVal) ? 'from' : 'to';
                beginDrag(cfg, side, slider, ev, true);
            });

            [cfg.from, cfg.to].forEach(function (input) {
                input.addEventListener('input', function () { render(cfg); });
                input.addEventListener('blur', function () { render(cfg); });
            });

            render(cfg);
        });
    }

    function sync(element) {
        if (!element) return;
        const wrap = element.classList && element.classList.contains('param-range')
            ? element
            : element.closest('.param-range');
        const cfg = wrap && configs.get(wrap);
        if (cfg) render(cfg);
    }

    window.DualRangeSlider = { init: init, sync: sync };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { init(document); });
    } else {
        init(document);
    }
})(window);
