/* =============================================================================
   Duplicate check — the create / edit forms
   -----------------------------------------------------------------------------
   - While the operator types an e-mail or a phone number, the server is asked
     whether the value is already taken. The answer is shown next to the field,
     so the duplicate is noticed BEFORE the form is submitted.
   - The check is DEBOUNCED: a request goes out only after the operator stopped
     typing for a moment.
   - The check is CANCELLED: an outdated request is aborted when a new one
     starts for the SAME field, so the server is never asked to answer a value
     nobody cares about. Email and phone are independent and never cancel each
     other.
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

        const inputs = {
            email: form.querySelector('input[name="Email"]'),
            phoneNumber: form.querySelector('input[name="PhoneNumber"]')
        };
        const excludeId = form.dataset.duplicateExcludeId || '';

        // Per-field state: an email check must never abort a phone check.
        const state = {
            email: { controller: null, requestId: 0, debounced: null },
            phoneNumber: { controller: null, requestId: 0, debounced: null }
        };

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

        async function check(field, value) {
            const trimmed = (value || '').trim();
            const own = state[field];
            if (!own) return;

            if (trimmed.length < MIN_LENGTH) {
                setMessage(field, '', null);
                return;
            }

            // Only the previous check of THIS field is obsolete.
            if (own.controller) {
                own.controller.abort();
                own.controller = null;
            }

            const requestId = ++own.requestId;
            const controller = new AbortController();
            own.controller = controller;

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

                // A slow answer of an older value must not overwrite the
                // message of the current value.
                if (requestId !== own.requestId) return;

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
                if (own.controller === controller) own.controller = null;
            }
        }

        Object.keys(inputs).forEach(function (field) {
            const input = inputs[field];
            if (!input) return;

            state[field].debounced = debounce(function (value) {
                check(field, value);
            }, DEBOUNCE_MS);

            // Clear a stale warning as soon as the operator edits the field.
            input.addEventListener('input', function () {
                setMessage(field, '', null);
                state[field].debounced(input.value);
            });
        });

        // The messages are cleared when the form is submitted: the server has
        // the last word anyway.
        form.addEventListener('submit', function () {
            Object.keys(state).forEach(function (field) {
                const own = state[field];
                own.requestId++;
                if (own.controller) {
                    own.controller.abort();
                    own.controller = null;
                }
                setMessage(field, '', null);
            });
        });
    }

    forms.forEach(wire);
})();
