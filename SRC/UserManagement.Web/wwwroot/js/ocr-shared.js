/* =============================================================================
   Shared helpers of the OCR flows
   -----------------------------------------------------------------------------
   The OCR UI lives in two places: the quick create flow
   (`quick-create-user.js`) and the identity document form (`ocr.js`). Both
   need the same helpers - the confidence badge, the kind of a field, the
   normalization of a date, the escape of a value.

   They are collected here so the two flows cannot drift apart: a change of
   the confidence thresholds or of the badge markup is made ONCE.
   ========================================================================== */
(function () {
    'use strict';

    // The thresholds of the confidence. They must match the ones of the
    // server (Ocr:MinConfidence / Ocr:HighConfidence).
    const MIN_CONFIDENCE = 0.60;
    const HIGH_CONFIDENCE = 0.85;

    const BADGE_ICONS = {
        high: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M20 6 9 17l-5-5"/></svg>',
        medium: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M12 9v4M12 17h.01"/><path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0Z"/></svg>',
        low: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M15 9l-6 6M9 9l6 6"/></svg>',
        missing: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M12 16v-4M12 8h.01"/></svg>'
    };

    const BADGE_LABELS = {
        high: 'Tin cậy cao',
        medium: 'Cần kiểm tra',
        low: 'Độ tin cậy thấp',
        missing: 'Không đọc được'
    };

    /**
     * Escapes a value for an innerHTML. The API answers are never trusted:
     * a value that contains HTML must not become markup.
     */
    function escapeHtml(value) {
        // The shared helper lives in site.js and is exposed on `window`.
        if (typeof window.escapeHtml === 'function') {
            return window.escapeHtml(value);
        }
        const div = document.createElement('div');
        div.textContent = value == null ? '' : String(value);
        return div.innerHTML;
    }

    /**
     * The kind of an OCR field: how much the operator has to trust it.
     */
    function kindOf(field) {
        if (!field) return null;
        if (!field.value || !String(field.value).trim()) return 'missing';
        if (field.confidence >= HIGH_CONFIDENCE) return 'high';
        if (field.confidence >= MIN_CONFIDENCE) return 'medium';
        return 'low';
    }

    /**
     * The badge of a field: an icon and a label.
     */
    function badgeHtml(kind) {
        const icon = BADGE_ICONS[kind] || BADGE_ICONS.missing;
        const label = BADGE_LABELS[kind] || BADGE_LABELS.missing;
        return icon + '<span>' + label + '</span>';
    }

    /**
     * Normalizes a date that the OCR read into the format an
     * <input type="date"> accepts.
     */
    function toIsoDate(value) {
        if (!value) return null;
        const raw = String(value).trim();

        // yyyy-MM-dd or yyyy/MM/dd
        let m = raw.match(/^(\d{4})[-/](\d{1,2})[-/](\d{1,2})$/);
        if (m) {
            return m[1] + '-' + m[2].padStart(2, '0') + '-' + m[3].padStart(2, '0');
        }

        // dd/MM/yyyy or dd-MM-yyyy
        m = raw.match(/^(\d{1,2})[-/](\d{1,2})[-/](\d{4})$/);
        if (m) {
            return m[3] + '-' + m[2].padStart(2, '0') + '-' + m[1].padStart(2, '0');
        }

        return null;
    }

    /**
     * Normalizes a gender that the OCR read into the value of the select.
     */
    function toGender(value) {
        if (!value) return null;
        const raw = String(value).trim().toLowerCase();
        if (raw.indexOf('nam') === 0 && raw.indexOf('nữ') === -1 && raw.indexOf('nu') === -1) return 'male';
        if (raw.indexOf('nữ') === 0 || raw.indexOf('nu') === 0) return 'female';
        if (raw === 'male' || raw === 'female' || raw === 'other') return raw;
        return null;
    }

    /**
     * True when the input holds a file.
     */
    function hasFile(input) {
        return !!(input && input.files && input.files.length > 0 && input.files[0].size > 0);
    }

    /**
     * True when the selected document type is a passport (no back image).
     */
    function isPassport(select) {
        const type = select ? select.value : 'CCCD';
        return type.toLowerCase() === 'passport';
    }

    /**
     * The list of the OCR fields, one row per field, with its confidence badge.
     * `labels` maps a field key to its Vietnamese label.
     */
    function renderFieldItems(fields, labels) {
        const map = labels || {};
        return Object.keys(fields || {}).map(function (key) {
            const f = fields[key] || {};
            const kind = kindOf(f);
            const pct = f.value ? Math.round((f.confidence || 0) * 100) + '%' : '—';
            const display = (f.value && String(f.value).trim()) ? f.value : 'Không đọc được';
            const emptyClass = (f.value && String(f.value).trim()) ? '' : ' is-empty';
            return '<li class="ocr-field-item">' +
                '<span class="ocr-field-name">' + escapeHtml(map[key] || key) + '</span>' +
                '<span class="ocr-field-value' + emptyClass + '">' + escapeHtml(display) + '</span>' +
                '<span class="ocr-badge ocr-badge-' + (kind || 'none') + '" title="Độ tin cậy ' + pct + '">' +
                badgeHtml(kind) +
                '</span>' +
                '</li>';
        }).join('');
    }

    /**
     * The warnings of the OCR: the fields the operator has to check.
     */
    function renderWarnings(warnings) {
        const list = warnings || [];
        if (!list.length) return '';
        return '<div class="ocr-warnings" role="status"><p class="ocr-warnings-title">Cần kiểm tra</p><ul class="ocr-warnings-list">' +
            list.map(function (w) { return '<li>' + escapeHtml(w) + '</li>'; }).join('') +
            '</ul></div>';
    }

    /**
     * The quality of the photo (Phase 9, F-02).
     *
     * It is ADVISORY: it never blocks the scan, it explains an empty result.
     * The level is a closed enumeration, so an unknown level is shown as
     * "none" rather than trusted.
     */
    var QUALITY_LABELS = {
        good: 'Ảnh tốt',
        acceptable: 'Ảnh chấp nhận được',
        poor: 'Ảnh kém',
        unusable: 'Ảnh không đọc được'
    };

    /**
     * The Vietnamese message of each issue code. The codes come from the API
     * as a closed enumeration; an unknown code is ignored rather than shown
     * raw, so the user never reads a machine identifier.
     */
    var QUALITY_MESSAGES = {
        blurry: 'Ảnh bị mờ, hãy chụp lại với máy ổn định hơn.',
        'too-dark': 'Ảnh quá tối, hãy chụp ở nơi có đủ ánh sáng.',
        overexposed: 'Ảnh bị chói sáng, hãy tránh hướng ánh sáng trực tiếp.',
        'low-contrast': 'Ảnh có độ tương phản thấp, hãy chụp trên nền đơn sắc.',
        'card-too-small': 'Giấy tờ chiếm quá ít diện tích ảnh, hãy chụp sát hơn.'
    };

    function qualityBadgeHtml(level) {
        var known = Object.prototype.hasOwnProperty.call(QUALITY_LABELS, level);
        var kind = known ? level : 'none';
        var icon = kind === 'good'
            ? '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M20 6 9 17l-5-5"/></svg>'
            : (kind === 'acceptable'
                ? '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><path d="M12 9v4M12 17h.01"/><path d="M10.3 3.9 1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0Z"/></svg>'
                : '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M15 9l-6 6M9 9l6 6"/></svg>');
        return '<span class="ocr-quality ocr-quality-' + kind + '">' + icon +
            '<span>' + escapeHtml(QUALITY_LABELS[level] || 'Ảnh') + '</span></span>';
    }

    /**
     * The row of the quality badge and the issues of the photo.
     */
    function renderQuality(quality) {
        if (!quality) return '';
        var level = quality.level || 'none';
        var score = Math.round((quality.score || 0) * 100);
        var poor = level === 'poor' || level === 'unusable';
        var messages = (quality.issues || []).map(function (issue) {
            return QUALITY_MESSAGES[issue];
        }).filter(function (message) { return !!message; });

        var html = '<div class="ocr-quality-row" role="status">' +
            qualityBadgeHtml(level) +
            '<span class="ocr-quality-score">' + score + '%</span>';
        if (poor) {
            html += '<span class="ocr-quality-hint">Ảnh chưa đủ chất lượng để đọc chính xác. Vui lòng chụp lại nếu kết quả bị thiếu.</span>';
        }
        html += '</div>';

        if (messages.length) {
            html += '<ul class="ocr-quality-issues">' +
                messages.map(function (m) { return '<li>' + escapeHtml(m) + '</li>'; }).join('') +
                '</ul>';
        }
        return html;
    }

    const PANEL_ICON =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' +
        '<path d="M3 7V5a2 2 0 0 1 2-2h2M17 3h2a2 2 0 0 1 2 2v2M21 17v2a2 2 0 0 1-2 2h-2M7 21H5a2 2 0 0 1-2-2v-2"/><path d="M7 8h10M7 12h6"/>' +
        '</svg>';

    /**
     * The whole result panel of an OCR scan. Both OCR flows render the same
     * panel, only the title and the subtitle differ.
     */
    function renderPanel(options) {
        const opts = options || {};
        return '<div class="ocr-panel" data-ocr-panel>' +
            '<div class="ocr-panel-head">' +
            '<span class="ocr-panel-icon" aria-hidden="true">' + PANEL_ICON + '</span>' +
            '<div class="min-w-0 flex-1">' +
            '<h3 class="ocr-panel-title">' + escapeHtml(opts.title || 'Kết quả quét tự động') + '</h3>' +
            '<p class="ocr-panel-sub">' + escapeHtml(opts.subtitle || '') + '</p>' +
            '</div>' +
            '<span class="ocr-panel-time">' + (opts.processingTimeMs || 0) + ' ms</span>' +
            '</div>' +
            '<ul class="ocr-field-list">' + renderFieldItems(opts.fields, opts.labels) + '</ul>' +
            renderQuality(opts.quality) +
            renderWarnings(opts.warnings) +
            '</div>';
    }

    /**
     * The panel shown when there is no result yet.
     *
     * It accepts the quality of the photo (Phase 9, F-02): an unreadable scan is
     * exactly the case where the user needs to know WHY, so the badge and the
     * issues are shown next to the "nothing could be read" message.
     */
    function renderEmptyPanel(message, quality) {
        return '<div class="ocr-panel ocr-panel-empty" role="status">' +
            '<p class="ocr-panel-sub">' + escapeHtml(message) + '</p>' +
            renderQuality(quality) +
            '</div>';
    }

    /**
     * Fills an input with a value and lets the page know about it, so the
     * validation and the other listeners see the new value.
     */
    function applyValue(input, value) {
        if (!input) return;
        input.value = value;
        input.dispatchEvent(new Event('input', { bubbles: true }));
        input.dispatchEvent(new Event('change', { bubbles: true }));
    }

    window.OcrShared = {
        MIN_CONFIDENCE,
        HIGH_CONFIDENCE,
        BADGE_ICONS,
        BADGE_LABELS,
        escapeHtml,
        kindOf,
        badgeHtml,
        toIsoDate,
        toGender,
        hasFile,
        isPassport,
        applyValue,
        renderFieldItems,
        renderWarnings,
        renderQuality,
        renderPanel,
        renderEmptyPanel
    };
})();
