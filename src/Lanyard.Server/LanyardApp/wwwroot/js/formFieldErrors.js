// formFieldErrors.js
//
// For forms that post natively (sign-in and its two-factor step): the browser still checks the
// required fields, but what's missing is shown under the field instead of in the browser's own
// bubble. Only field names are sent to .NET, never what was typed. See FormFieldErrors.razor.

let detach = null;

export function attach(formSelector, dotNetRef) {
    detach?.();

    const missing = new Set();
    let first = null;
    let timer = 0;

    const inForm = el => el?.form?.matches(formSelector) && !!el.name;

    // One event per empty field, all fired by the same press; they're reported together.
    function onInvalid(event) {
        if (!inForm(event.target)) {
            return;
        }

        event.preventDefault();
        first ??= event.target;
        missing.add(event.target.name);
        clearTimeout(timer);
        timer = setTimeout(() => {
            first?.focus();
            first = null;
            dotNetRef.invokeMethodAsync('ReportMissing', [...missing]);
        }, 0);
    }

    function onInput(event) {
        if (inForm(event.target) && missing.delete(event.target.name)) {
            dotNetRef.invokeMethodAsync('ReportFilled', event.target.name);
        }
    }

    // "invalid" doesn't bubble, so it's caught on the way down.
    document.addEventListener('invalid', onInvalid, true);
    document.addEventListener('input', onInput, true);

    detach = () => {
        clearTimeout(timer);
        document.removeEventListener('invalid', onInvalid, true);
        document.removeEventListener('input', onInput, true);
        detach = null;
    };
}

export function dispose() {
    detach?.();
}
