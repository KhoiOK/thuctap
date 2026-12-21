(function () {
    'use strict';

    var form = document.querySelector('[data-auth-form]');
    if (!form) return;

    var password = form.querySelector('[data-testid="login-password"]');
    var toggle = form.querySelector('[data-password-toggle]');
    var openIcon = toggle && toggle.querySelector('[data-eye-open]');
    var closedIcon = toggle && toggle.querySelector('[data-eye-closed]');

    if (password && toggle) {
        toggle.addEventListener('click', function () {
            var show = password.type === 'password';
            password.type = show ? 'text' : 'password';
            toggle.setAttribute('aria-pressed', String(show));
            toggle.setAttribute('aria-label', show ? 'Ẩn mật khẩu' : 'Hiện mật khẩu');
            if (openIcon) openIcon.classList.toggle('hidden', show);
            if (closedIcon) closedIcon.classList.toggle('hidden', !show);
            password.focus();
        });
    }

    var submit = form.querySelector('[data-submit-button]');
    var label = form.querySelector('[data-submit-label]');
    var icon = form.querySelector('[data-submit-icon]');
    var spinner = form.querySelector('[data-submit-spinner]');

    // Native validation would block the request before our loading state is shown;
    // novalidate lets jQuery Validate handle field errors and keeps the form usable.
    form.addEventListener('submit', function (event) {
        if (event.defaultPrevented) return;

        if (submit && submit.disabled) {
            event.preventDefault();
            return;
        }

        var validator = window.jQuery && window.jQuery.validator
            ? window.jQuery(form).data('validator')
            : null;
        if (validator && !validator.form()) {
            event.preventDefault();
            return;
        }

        if (submit) submit.disabled = true;
        if (label) label.textContent = 'Đang đăng nhập…';
        if (icon) icon.classList.add('hidden');
        if (spinner) spinner.classList.remove('hidden');
    });

    // Never leave the button stuck if the navigation is interrupted.
    window.addEventListener('pageshow', function (event) {
        if (event.persisted && submit && submit.disabled) {
            submit.disabled = false;
            if (label) label.textContent = 'Đăng nhập';
            if (icon) icon.classList.remove('hidden');
            if (spinner) spinner.classList.add('hidden');
        }
    });
})();
