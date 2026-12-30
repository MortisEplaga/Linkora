(function (window) {
    'use strict';

    const SWIPE_THRESHOLD = 40;

    function addSwipe(el, onNext, onPrev) {
        if (!el) return;
        let startX = 0;
        let startY = 0;
        let tracking = false;
        let swiped = false;

        el.addEventListener('touchstart', e => {
            if (e.touches.length !== 1) { tracking = false; return; }
            const t = e.touches[0];
            startX = t.clientX;
            startY = t.clientY;
            tracking = true;
            swiped = false;
        }, { passive: true });

        el.addEventListener('touchend', e => {
            if (!tracking) return;
            tracking = false;
            const t = e.changedTouches[0];
            const dx = t.clientX - startX;
            const dy = t.clientY - startY;
            if (Math.abs(dx) < SWIPE_THRESHOLD || Math.abs(dx) < Math.abs(dy)) return;
            swiped = true;
            if (dx < 0) onNext(); else onPrev();
        }, { passive: true });

        el.addEventListener('touchcancel', () => { tracking = false; }, { passive: true });

        el.addEventListener('click', e => {
            if (!swiped) return;
            swiped = false;
            e.preventDefault();
            e.stopPropagation();
        }, true);
    }

    function activateSlideMedia(slide) {
        if (!slide) return;
        slide.querySelectorAll('[data-src]').forEach(el => {
            if (!el.dataset.src) return;
            el.src = el.dataset.src;
            el.removeAttribute('data-src');
            if (el.dataset.srcset) {
                el.srcset = el.dataset.srcset;
                el.removeAttribute('data-srcset');
            }
            if (el.dataset.sizes) {
                el.sizes = el.dataset.sizes;
                el.removeAttribute('data-sizes');
            }
        });
    }

    function pauseVideos(root, exceptSlide) {
        root.querySelectorAll('video').forEach(v => {
            if (exceptSlide && exceptSlide.contains(v)) return;
            if (!v.paused) v.pause();
        });
    }

    class CardCarousel {
        constructor(root) {
            this.root = root;
            this.track = root.querySelector('.pc-track');
            if (!this.track) return;

            this.slides = Array.from(this.track.children);
            this.count = this.slides.length;
            this.index = 0;
            this.counter = root.querySelector('.pc-counter');
            this.prevBtn = root.querySelector('.pc-prev');
            this.nextBtn = root.querySelector('.pc-next');
            this.dots = Array.from(root.querySelectorAll('.pc-dot'));

            activateSlideMedia(this.slides[0]);

            if (this.count < 2) {
                if (this.prevBtn) this.prevBtn.style.display = 'none';
                if (this.nextBtn) this.nextBtn.style.display = 'none';
                if (this.counter) this.counter.style.display = 'none';
                return;
            }

            activateSlideMedia(this.slides[1]);

            this.prevBtn?.addEventListener('click', e => this.onArrowClick(e, -1));
            this.nextBtn?.addEventListener('click', e => this.onArrowClick(e, 1));
            this.dots.forEach(dot => dot.addEventListener('click', e => {
                e.preventDefault();
                e.stopPropagation();
                this.go(parseInt(dot.dataset.index, 10) || 0);
            }));
            addSwipe(this.root, () => this.go(this.index + 1), () => this.go(this.index - 1));
        }

        onArrowClick(e, dir) {
            e.preventDefault();
            e.stopPropagation();
            this.go(this.index + dir);
        }

        go(i) {
            this.index = (i + this.count) % this.count;
            this.track.style.transform = `translateX(-${this.index * 100}%)`;
            activateSlideMedia(this.slides[this.index]);
            activateSlideMedia(this.slides[(this.index + 1) % this.count]);
            if (this.counter) this.counter.textContent = `${this.index + 1} / ${this.count}`;
            this.dots.forEach((dot, idx) => dot.classList.toggle('pc-dot-active', idx === this.index));
        }
    }

    const DetailsGallery = (function () {
        let initialized = false;
        let track = null;
        let counter = null;
        let thumbs = [];
        let count = 0;
        let index = 0;

        function go(i) {
            if (!track || count === 0) return;
            index = (i + count) % count;
            track.style.transform = `translateX(-${index * 100}%)`;
            activateSlideMedia(track.children[index]);
            activateSlideMedia(track.children[(index + 1) % count]);
            if (counter) counter.textContent = `${index + 1} / ${count}`;
            thumbs.forEach((t, idx) => t.classList.toggle('dg-thumb-active', idx === index));
            pauseVideos(track, track.children[index]);
        }

        function move(dir) {
            go(index + dir);
        }

        function init() {
            if (initialized) return;
            track = document.getElementById('dgTrack');
            if (!track) return;
            initialized = true;

            count = track.children.length;
            counter = document.getElementById('dgCounter');
            const thumbsRoot = document.getElementById('dgThumbs');
            thumbs = thumbsRoot ? Array.from(thumbsRoot.querySelectorAll('.dg-thumb')) : [];

            activateSlideMedia(track.children[0]);
            activateSlideMedia(track.children[1]);

            addSwipe(document.getElementById('dgViewport'), () => move(1), () => move(-1));

            document.addEventListener('keydown', e => {
                if (document.getElementById('lb')?.classList.contains('open')) return;
                const tag = document.activeElement?.tagName;
                if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
                if (e.key === 'ArrowLeft') move(-1);
                else if (e.key === 'ArrowRight') move(1);
            });
        }

        return { init, go, move };
    })();

    function initAll() {
        document.querySelectorAll('[data-pc-carousel]').forEach(el => {
            if (!el.dataset.pcReady) {
                el.dataset.pcReady = '1';
                new CardCarousel(el);
            }
        });
        DetailsGallery.init();
    }

    window.DetailsGallery = DetailsGallery;
    window.MediaCarousel = { init: initAll, CardCarousel };

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', initAll);
    else initAll();
})(window);