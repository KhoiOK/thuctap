/* =============================================================================
   Live search — the user list
   -----------------------------------------------------------------------------
   - The search box asks the server as the user types, but only after the user
     has stopped for a moment (debounce), so a fast typist produces ONE request
     instead of one per keystroke.
   - A request that is still in flight when a new one starts is ABORTED
     (AbortController), so the server is not asked to answer a query nobody
     wants to see any more.
   - The answers are applied in order: a slow answer of an OLD query can never
     overwrite the rows of a NEW query.
   - The list stays usable when JavaScript is off: the form still submits, the
     button still works, and the page reloads. The live search is an
     enhancement, never a requirement.
   ========================================================================== */
(function () {
    'use strict';

    const $$ = (sel, root = document) => Array.from(root.querySelectorAll(sel));

    const form = document.querySelector('[data-search-form]');
    if (!form) return;

    const input = form.querySelector('input[name="keyword"]');
    const tbody = document.querySelector('[data-users-tbody]');
    if (!input || !tbody) return;

    // The URL of the JSON endpoint. It is rendered by the view so the search
    // works whatever the route of the page is.
    const endpoint = form.dataset.searchUrl;
    if (!endpoint) return;

    // How long the user has to stop typing before the request goes out.
    const DEBOUNCE_MS = 300;

    // The value that was last asked for. The server is only asked when the
    // value actually CHANGED - the same query is never sent twice.
    let lastRequested = null;

    // The controller of the request that is in flight, so it can be aborted.
    let inflight = null;

    // The number of the newest request. An answer whose number is not the
    // newest one is dropped: it belongs to an older query.
    let latestRequestId = 0;

    // ---------------------------------------------------------------
    //  Rendering
    // ---------------------------------------------------------------

    function escapeHtml(value) {
        // The shared helper lives in site.js and is exposed on `window`.
        if (typeof window.escapeHtml === 'function') {
            return window.escapeHtml(value);
        }
        const div = document.createElement('div');
        div.textContent = value == null ? '' : String(value);
        return div.innerHTML;
    }

    function genderBadge(gender) {
        switch (gender) {
            case 'male':   return '<span class="badge badge-brand">Nam</span>';
            case 'female': return '<span class="badge badge-danger">Nữ</span>';
            case 'other':  return '<span class="badge badge-warning">Khác</span>';
            default:       return '<span class="badge badge-neutral">—</span>';
        }
    }

    function initialOf(name) {
        const trimmed = (name || '').trim();
        return trimmed ? trimmed.charAt(0).toUpperCase() : '?';
    }

    function formatDate(value) {
        // The API sends an ISO 8601 timestamp (UTC). The day is rendered in the
        // local time zone of the browser, which is what the user expects.
        const date = new Date(value);
        if (isNaN(date.getTime())) return '—';
        return String(date.getDate()).padStart(2, '0') + '/'
            + String(date.getMonth() + 1).padStart(2, '0') + '/'
            + date.getFullYear();
    }

    function renderRows(items, startIndex) {
        if (!items || !items.length) {
            tbody.innerHTML =
                '<tr class="live-search-empty">' +
                '<td colspan="7" class="text-center py-10 text-ink-400 dark:text-ink-500">' +
                'Không tìm thấy kết quả phù hợp.' +
                '</td></tr>';
            return;
        }

        const rows = items.map(function (item, index) {
            const id = String(item.id || '');
            const shortId = id.slice(0, 8);
            const detailUrl = '/Users/Details/' + id;

            return '<tr class="group">' +
                '<td class="text-ink-400 dark:text-ink-500 text-xs tabular-nums" data-label="#" data-index="true">'
                    + (startIndex + index + 1) + '</td>' +

                '<td data-primary="true">' +
                    '<div class="flex items-center gap-3 min-w-0">' +
                        '<span class="avatar w-10 h-10 text-sm shrink-0" aria-hidden="true">'
                            + escapeHtml(initialOf(item.fullName)) + '</span>' +
                        '<div class="min-w-0">' +
                            '<a href="' + detailUrl + '" class="block font-semibold text-ink-900 dark:text-white '
                                + 'hover:text-brand-600 dark:hover:text-brand-400 transition-colors truncate">'
                                + escapeHtml(item.fullName) + '</a>' +
                            '<span class="block text-xs text-ink-400 dark:text-ink-500 truncate">ID: '
                                + escapeHtml(shortId) + '</span>' +
                        '</div>' +
                    '</div>' +
                '</td>' +

                '<td data-label="Liên hệ">' +
                    '<div class="min-w-0">' +
                        '<a href="mailto:' + escapeHtml(item.email) + '" class="block text-sm text-ink-700 '
                            + 'dark:text-ink-200 hover:text-brand-600 dark:hover:text-brand-400 transition-colors truncate">'
                            + escapeHtml(item.email) + '</a>' +
                        '<span class="block text-xs text-ink-400 dark:text-ink-500 tabular-nums">'
                            + escapeHtml(item.phoneNumber) + '</span>' +
                    '</div>' +
                '</td>' +

                '<td class="hidden lg:table-cell" data-label="Giới tính">' + genderBadge(item.gender) + '</td>' +

                '<td class="hidden md:table-cell text-center" data-label="Giấy tờ">' +
                    (item.identityDocumentCount > 0
                        ? '<span class="badge badge-success" title="' + item.identityDocumentCount + ' giấy tờ">'
                            + item.identityDocumentCount + '</span>'
                        : '<span class="badge badge-neutral">—</span>') +
                '</td>' +

                '<td data-label="Ngày tạo">' +
                    '<span class="text-sm tabular-nums whitespace-nowrap">'
                        + escapeHtml(formatDate(item.createdAt)) + '</span>' +
                '</td>' +

                '<td data-actions="true">' +
                    '<div class="flex items-center justify-end gap-1">' +
                        '<a href="' + detailUrl + '" class="icon-btn w-9 h-9" title="Xem chi tiết" '
                            + 'aria-label="Xem chi tiết ' + escapeHtml(item.fullName) + '">'
                            + '<svg class="icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" '
                                + 'stroke-linecap="round" stroke-linejoin="round">'
                                + '<path d="M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7-10-7-10-7Z" /><circle cx="12" cy="12" r="3" /></svg>'
                            + '</a>' +
                    '</div>' +
                '</td>' +
            '</tr>';
        });

        tbody.innerHTML = rows.join('');
    }

    function setStatus(message, kind) {
        const host = document.querySelector('[data-search-status]');
        if (!host) return;
        host.textContent = message || '';
        host.classList.toggle('hidden', !message);
        host.classList.toggle('text-danger-600', kind === 'error');
        host.classList.toggle('text-ink-400', kind !== 'error');
        host.classList.toggle('dark:text-ink-500', kind !== 'error');
    }

    function setBusy(busy) {
        const table = document.querySelector('[data-users-table]');
        if (table) table.setAttribute('aria-busy', busy ? 'true' : 'false');
        document.body.classList.toggle('is-searching', busy);
    }

    // ---------------------------------------------------------------
    //  The request
    // ---------------------------------------------------------------

    async function run(keyword) {
        const trimmed = (keyword || '').trim();

        // The same query is never sent twice.
        if (trimmed === lastRequested) return;
        lastRequested = trimmed;

        // A request that is still in flight is not needed any more.
        if (inflight) {
            inflight.abort();
            inflight = null;
        }

        const requestId = ++latestRequestId;
        const controller = new AbortController();
        inflight = controller;

        const page = form.querySelector('input[name="page"]');
        const sortBy = form.querySelector('input[name="sortBy"]');
        const sortOrder = form.querySelector('input[name="sortOrder"]');

        const url = new URL(endpoint, window.location.origin);
        url.searchParams.set('keyword', trimmed);
        url.searchParams.set('page', page ? page.value : '1');
        url.searchParams.set('pageSize', '10');
        url.searchParams.set('sortBy', sortBy ? sortBy.value : 'createdAt');
        url.searchParams.set('sortOrder', sortOrder ? sortOrder.value : 'desc');

        setBusy(true);
        setStatus('Đang tìm kiếm…', 'info');

        try {
            const response = await fetch(url.toString(), {
                method: 'GET',
                headers: { 'Accept': 'application/json', 'X-Requested-With': 'XMLHttpRequest' },
                credentials: 'same-origin',
                signal: controller.signal
            });

            if (!response.ok) {
                throw new Error('HTTP ' + response.status);
            }

            const payload = await response.json();

            // The answer of an OLD query is dropped: the user has typed
            // something else in the meantime and does not want this result.
            if (requestId !== latestRequestId) return;

            if (!payload || payload.ok !== true) {
                setStatus((payload && payload.message) || 'Không tìm được kết quả.', 'error');
                return;
            }

            const items = payload.items || [];
            const startIndex = ((payload.page || 1) - 1) * (payload.pageSize || 10);

            renderRows(items, startIndex);

            const count = payload.totalItems || 0;
            setStatus(
                count === 0
                    ? 'Không có kết quả nào khớp với từ khóa.'
                    : 'Tìm thấy ' + count.toLocaleString('vi-VN') + ' kết quả.',
                'info');

            updateResultCount(count);
            updatePager(payload, trimmed);

            // The URL follows the query, so the page can be shared, bookmarked
            // or reloaded with the same result.
            updateAddressBar(trimmed);
        } catch (err) {
            // An abort is not an error: it is the normal outcome of a new query.
            if (err && err.name === 'AbortError') return;

            // The answer of an old query is dropped here too.
            if (requestId !== latestRequestId) return;

            setStatus('Không thể tìm kiếm. Vui lòng thử lại.', 'error');
        } finally {
            if (inflight === controller) {
                inflight = null;
                setBusy(false);
            }
        }
    }

    function updateResultCount(count) {
        const pill = document.querySelector('[data-result-count]');
        if (pill) {
            pill.textContent = count.toLocaleString('vi-VN') + ' kết quả';
        }
    }

    /**
     * Rewrites the links of the pager so they carry the CURRENT keyword.
     *
     * <para>
     * The pager is rendered by the server with the keyword of the page that was
     * loaded. After a live search the rows on screen belong to a different
     * query, so the old links would show the page 2 of the PREVIOUS query.
     * The links are rewritten here - and the pager is hidden when the new
     * result fits on a single page, because there is nothing to page.
     * </para>
     */
    function updatePager(payload, trimmed) {
        const pager = document.querySelector('[data-pagination]');
        if (!pager) return;

        const totalPages = payload.totalPages || 0;
        const totalItems = payload.totalItems || 0;

        // Nothing to page: the whole result fits on one page. Only the PAGER
        // is hidden - the page-size selector and the summary stay, they are
        // still useful.
        const nav = pager.querySelector('[data-pagination-nav]');
        if (nav) {
            nav.hidden = totalPages <= 1;
        }

        if (totalPages <= 1) {
            return;
        }

        $$('a[href]', pager).forEach(function (link) {
            try {
                const url = new URL(link.href, window.location.origin);
                if (trimmed) {
                    url.searchParams.set('keyword', trimmed);
                } else {
                    url.searchParams.delete('keyword');
                }
                // The live search always starts at the first page.
                url.searchParams.set('page', '1');
                link.href = url.toString();
            } catch (e) { /* noop */ }
        });

        // The summary line follows the new result.
        const summary = pager.querySelector('[data-pagination-summary]');
        if (summary) {
            const pageSize = payload.pageSize || 10;
            const page = payload.page || 1;
            const start = (page - 1) * pageSize + 1;
            const end = Math.min(page * pageSize, totalItems);
            summary.textContent = start + '–' + end;
        }
    }

    // ---------------------------------------------------------------
    //  Wiring
    // ---------------------------------------------------------------

    // The debounce: the request goes out only after the user has stopped for
    // DEBOUNCE_MS. The helper lives in site.js and is exposed on `window`.
    const debounced = (typeof window.debounce === 'function')
        ? window.debounce(run, DEBOUNCE_MS)
        : run;

    input.addEventListener('input', function () {
        debounced(input.value);
    });

    // The Escape key clears the field and the list goes back to everything.
    input.addEventListener('keydown', function (e) {
        if (e.key !== 'Escape') return;
        if (!input.value) return;
        e.preventDefault();
        input.value = '';
        lastRequested = null;
        run('');
    });

    // The form submits normally: the button and the ENTER key do a full
    // request, and the server renders the authoritative result. The live
    // search is an ENHANCEMENT of the typing, not a replacement of the form -
    // so the page still works the way it always did, and the server-rendered
    // empty state is still reachable.
    //
    // The search that the live search already made is not thrown away: it
    // updated the rows on screen, and the reload shows the same result with
    // the pagination and the statistics of the server.
    form.addEventListener('submit', function () {
        // The query is answered by the server now, so the live search must not
        // send it a second time.
        lastRequested = null;
    });

    function updateAddressBar(keyword) {
        try {
            const url = new URL(window.location.href);
            if (keyword) {
                url.searchParams.set('keyword', keyword);
            } else {
                url.searchParams.delete('keyword');
            }
            url.searchParams.set('page', '1');
            window.history.replaceState({}, '', url.toString());
        } catch (e) { /* noop */ }
    }

    // The browser's back/forward buttons change the query in the URL - the
    // list must follow.
    window.addEventListener('popstate', function () {
        const keyword = new URL(window.location.href).searchParams.get('keyword') || '';
        if (input.value === keyword) return;
        input.value = keyword;
        lastRequested = null;
        run(keyword);
    });
})();
