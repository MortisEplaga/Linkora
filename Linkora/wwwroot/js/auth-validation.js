// Shared client-side validation helpers for auth forms (modal + standalone register page).
// NOTE: these are convenience checks only — the server intentionally does not enforce them.
(function () {
    const ALLOWED_EMAIL_TLDS = [
        'com', 'net', 'org', 'info', 'biz',
        'by', 'lv', 'lt', 'ee', 'ru', 'ua', 'pl', 'de', 'fr', 'es', 'it', 'nl',
        'uk', 'se', 'fi', 'dk', 'no', 'cz', 'sk', 'hu', 'ro', 'bg', 'gr', 'pt',
        'ch', 'at', 'be', 'ie', 'kz', 'uz', 'az', 'ge', 'kg', 'tj', 'tm', 'md',
        'rs', 'hr', 'ba', 'me', 'mk', 'al',
    ];

    // International phone: optional '+', digits, spaces, dashes, parentheses.
    // After stripping separators, 7-15 digits (country code + number).
    function isValidPhone(v) {
        const s = (v || '').trim();
        if (!s) return false;
        if (!/^\+?[0-9][0-9\s\-()]{5,18}[0-9]$/.test(s)) return false;
        const digits = s.replace(/\D/g, '');
        return digits.length >= 7 && digits.length <= 15;
    }

    function getEmailDomain(email) {
        const m = /^[^\s@]+@([^\s@]+)$/.exec((email || '').trim());
        return m ? m[1].toLowerCase() : null;
    }

    function isValidEmailDomain(email) {
        const domain = getEmailDomain(email);
        if (!domain) return false;
        const tld = domain.split('.').pop();
        return ALLOWED_EMAIL_TLDS.includes(tld);
    }

    function isValidEmail(email) {
        const v = (email || '').trim();
        if (!v) return false;
        const emailRegex = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
        return emailRegex.test(v) && isValidEmailDomain(v);
    }

    // Returns the i18n key of the email error, or '' when the email is valid.
    function emailErrorMessage(email) {
        const v = (email || '').trim();
        if (!v) return '';
        const emailRegex = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;
        if (!emailRegex.test(v)) return 'auth_email_invalid';
        if (!isValidEmailDomain(v)) return 'auth_email_domain_invalid';
        return '';
    }

    function setError(el, message) {
        if (!el) return;
        if (message) {
            el.textContent = translate(message);
            el.style.display = 'block';
        } else {
            el.style.display = 'none';
        }
    }

    // Wires validation into the standalone /Account/Register form.
    function initRegisterPageValidation() {
        const form = document.getElementById('registerPageForm');
        if (!form) return;

        const emailEl = document.getElementById('pageRegEmail');
        const phoneEl = document.getElementById('pageRegPhone');
        const emailErr = document.getElementById('pageEmailError');
        const emailDomainErr = document.getElementById('pageEmailDomainError');
        const phoneErr = document.getElementById('pagePhoneError');

        const auth = window.AuthValidation;
        if (!auth || !emailEl || !phoneEl) return;

        // Error messages are shown only after the user finishes typing a field
        // (blur), or on submit — not while the field is being edited.
        function showErrors() {
            let ok = true;

            const emailVal = emailEl.value.trim();
            if (emailVal) {
                const msg = auth.emailErrorMessage(emailVal);
                auth.setError(emailErr, msg === 'auth_email_invalid' ? msg : '');
                auth.setError(emailDomainErr, msg === 'auth_email_domain_invalid' ? msg : '');
                if (msg) ok = false;
            } else {
                auth.setError(emailErr, '');
                auth.setError(emailDomainErr, '');
            }

            // Phone is optional on the standalone page, but if present it must be valid.
            const phoneVal = phoneEl.value.trim();
            if (phoneVal) {
                const valid = auth.isValidPhone(phoneVal);
                auth.setError(phoneErr, valid ? '' : 'auth_phone_invalid');
                if (!valid) ok = false;
            } else {
                auth.setError(phoneErr, '');
            }

            return ok;
        }

        function clearFieldError(el, errEls) {
            const val = el.value.trim();
            const valid = el === emailEl ? auth.emailErrorMessage(val) === '' : (val === '' || auth.isValidPhone(val));
            if (valid) errEls.forEach(err => auth.setError(err, ''));
        }

        form.addEventListener('submit', function (e) {
            if (!showErrors()) e.preventDefault();
        });
        [emailEl, phoneEl].forEach(el => {
            if (!el) return;
            const errEls = el === emailEl ? [emailErr, emailDomainErr] : [phoneErr];
            el.addEventListener('input', () => clearFieldError(el, errEls));
            el.addEventListener('blur', showErrors);
        });
    }

    window.AuthValidation = {
        ALLOWED_EMAIL_TLDS,
        isValidPhone,
        isValidEmail,
        isValidEmailDomain,
        emailErrorMessage,
        setError,
        initRegisterPageValidation,
    };
})();

document.addEventListener('DOMContentLoaded', function () {
    window.AuthValidation?.initRegisterPageValidation();
});
