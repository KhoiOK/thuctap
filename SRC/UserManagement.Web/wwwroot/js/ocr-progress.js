/* =============================================================================
   OCR progress indicator
   -----------------------------------------------------------------------------
   The scan of an identity document takes a few seconds. The user has to know
   that the application is working and has not frozen, so a progress panel is
   shown while the request is on its way.

   The progress is INDETERMINATE: the exact duration of a scan is not known in
   advance, so a fake percentage would be a lie. What the user gets is honest:
   the steps that are being worked on, and an animated bar that shows the work
   is still running.
   ========================================================================== */
(function () {
    'use strict';

    const STEPS = [
        { key: 'upload', label: 'Tải ảnh lên' },
        { key: 'scan', label: 'Đọc thông tin' },
        { key: 'result', label: 'Đối chiếu kết quả' }
    ];

    function create(host) {
        if (!host) return null;

        const element = document.createElement('div');
        element.className = 'ocr-progress';
        element.setAttribute('role', 'status');
        element.setAttribute('aria-live', 'polite');
        element.hidden = true;

        element.innerHTML =
            '<div class="ocr-progress-head">' +
                '<svg class="icon animate-spin" viewBox="0 0 24 24" fill="none" stroke="currentColor" ' +
                    'stroke-width="2.5" stroke-linecap="round" aria-hidden="true">' +
                    '<path d="M21 12a9 9 0 1 1-6.219-8.56" stroke-linecap="round" stroke-linejoin="round"/>' +
                '</svg>' +
                '<span data-ocr-progress-title>Đang nhận diện…</span>' +
            '</div>' +
            '<div class="ocr-progress-track mt-2.5" aria-hidden="true">' +
                '<div class="ocr-progress-bar"></div>' +
            '</div>' +
            '<div class="ocr-progress-steps">' +
                STEPS.map(function (step, index) {
                    return '<span class="ocr-progress-step' + (index === 0 ? ' is-current' : '') + '" ' +
                        'data-ocr-step="' + step.key + '">' + step.label + '</span>';
                }).join('') +
            '</div>';

        host.appendChild(element);

        const titleEl = element.querySelector('[data-ocr-progress-title]');
        const stepEls = {};
        STEPS.forEach(function (step) {
            stepEls[step.key] = element.querySelector('[data-ocr-step="' + step.key + '"]');
        });

        function setStep(key) {
            const index = STEPS.findIndex(function (step) { return step.key === key; });
            if (index < 0) return;

            STEPS.forEach(function (step, i) {
                const el = stepEls[step.key];
                if (!el) return;
                el.classList.toggle('is-current', i === index);
                el.classList.toggle('is-done', i < index);
            });
        }

        return {
            /** Shows the panel and moves to the given step. */
            start: function (stepKey, title) {
                element.hidden = false;
                if (title && titleEl) titleEl.textContent = title;
                setStep(stepKey || 'scan');
            },

            /** Moves to another step without hiding the panel. */
            step: function (stepKey, title) {
                if (title && titleEl) titleEl.textContent = title;
                setStep(stepKey);
            },

            /** Hides the panel. */
            stop: function () {
                element.hidden = true;
            }
        };
    }

    window.OcrProgress = { create, STEPS };
})();
