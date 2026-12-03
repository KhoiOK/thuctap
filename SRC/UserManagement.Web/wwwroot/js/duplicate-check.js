/* =============================================================================
   Duplicate check — the create / edit forms
   -----------------------------------------------------------------------------
   - While the operator types an e-mail or a phone number, the server is asked
     whether the value is already taken. The answer is shown next to the field,
     so the duplicate is noticed BEFORE the form is submitted.
   - The check is DEBOUNCED: a request goes out only after the operator stopped
     typing for a moment.
   - The check is CANCELLED: an outdated request is aborted when a new one
     starts, so the server is never asked to answer a value nobody cares about.
   - The check is a PRE-CHECK, not a guarantee: the unique index of the
     database is the authority. Two operators can still race each other, and
     the API answers 409 in that case.
   ========================================================================== */
(function () {
    'use strict';

    const DEBOUNCE_MS = 400;
    const MIN_LENGTH = 5;

    // The form carries the URL of the endpoint.
    const forms = Array.from(document.querySelectorAll('[data-duplicate-check]'));

    function debounce(fn, wait) {
        let t;
        return function (...args) {
            clearTimeout(t);
            t = setTimeout(() => fn.apply(this, args), wait);
        };
    }

    /**
     * Wires the duplicate check of ONE form.
     */
    function wire(form) {
        const endpoint = form.dataset.duplicateCheck;
        if (!endpoint) return;

        const emailInput = form.querySelector('input[name="Email"]');
        const phoneInput = form.querySelector('input[name="PhoneNumber"]');
        const excludeId = form.dataset.duplicateExcludeId || '';

        // One controller for the whole form: a new check aborts the previous one.
        let inflight = null;

        const messages = {
            email: form.querySelector('[data-duplicate-message="email"]'),
            phoneNumber: form.querySelector('[data-duplicate-message="phoneNumber"]')
        };

        function setMessage(field, text, kind) {
            const host = messages[field];
            if (!host) return;
            host.textContent = text || '';
            host.classList.toggle('hidden', !text);
            host.classList.toggle('text-danger-600', kind === 'error');
            host.classList.toggle('text-warning-600', kind === 'warning');
            host.classList.toggle('text-ink-400', !text);
            host.classList.toggle('dark:text-ink-500', !text);
        }

        function clearMessages() {
            setMessage('email', '', null);
            setMessage('phoneNumber', '', null);
        }

        async function check(field, value) {
            const trimmed = (value || '').trim();
            if (trimmed.length < MIN_LENGTH) {
                setMessage(field, '', null);
                return;
            }

            // The previous check is not needed any more.
            if (inflight) {
                inflight.abort();
                inflight = null;
            }

            const controller = new AbortController();
            inflight = controller;

            const url = new URL(endpoint, window.location.origin);
            url.searchParams.set(field, trimmed);
            if (excludeId) url.searchParams.set('excludeId', excludeId);

            try {
                const response = await fetch(url.toString(), {
                    method: 'GET',
                    headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' },
                    credentials: 'same-origin',
                    signal: controller.signal
                });

                if (!response.ok) return;

                const payload = await response.json();
                if (!payload || payload.ok !== true) return;

                if (payload.duplicate === true && payload.field === field) {
                    setMessage(field, payload.message || 'Giá trị này đã tồn tại.', 'warning');
                } else {
                    setMessage(field, '', null);
                }
            } catch (err) {
                // An abort is the normal outcome of a new check.
                if (err && err.name === 'AbortError') return;
                // The check is a convenience: when it fails, the form must
                // still work, so nothing is shown.
                setMessage(field, '', null);
            } finally {
                if (inflight === controller) inflight = null;
            }
        }

        const debouncedCheck = debounce((field, value) => check(field, value), DEBOUNCE_MS);

        if (emailInput) {
            emailInput.addEventListener('input', function () {
                debouncedCheck('email', emailInput.value);
            });
        }

        if (phoneInput) {
            phoneInput.addEventListener('input', function () {
                debouncedCheck('phoneNumber', phoneInput.value);
            });
        }

        // When the operator edits a field that was flagged, the warning about
        // the other field is no longer trustworthy.
        form.addEventListener('input', function (e) {
            if (e.target === emailInput) setMessage('email', '', null);
            if (e.target === phoneInput) setMessage('phoneNumber', '', null);
        });

        // The messages are cleared when the form is submitted: the server has
        // the last word anyway.
        form.addEventListener('submit', clearMessages);
    }

    forms.forEach(wire);
})();
