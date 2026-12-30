// controlNames.js
(() => {
    // Fluent leaves some controls without a name for screen readers: an aria-label on a text box stays on
    // the outer element instead of reaching the <input> inside it, and a dropdown can lose its field's
    // label. Passes the name on to the control itself, as pages and dialogs appear.
    const setName = (control, name) => {
        if (control && name && control.getAttribute('aria-label') !== name) {
            control.setAttribute('aria-label', name);
        }
    };

    const nameControls = () => {
        for (const host of document.querySelectorAll('fluent-text-input[aria-label], fluent-textarea[aria-label]')) {
            setName(host.shadowRoot?.querySelector('#control'), host.getAttribute('aria-label'));
        }

        // A toast's close button is an icon with no words.
        for (const button of document.querySelectorAll('fluent-toast-b > fluent-button[slot="action"]:not([aria-label])')) {
            setName(button, 'Close');
        }

        for (const button of document.querySelectorAll('fluent-dropdown button[role="combobox"]:not([aria-labelledby])')) {
            const dropdown = button.closest('fluent-dropdown');
            const label = dropdown.closest('fluent-field')?.querySelector('label');
            setName(button, dropdown.getAttribute('aria-label') ?? label?.textContent.replaceAll('*', '').trim());
        }
    };

    let naming = 0;
    const namingObserver = new MutationObserver(() => {
        naming ||= setTimeout(() => {
            naming = 0;
            nameControls();
        }, 250);
    });

    namingObserver.observe(document.body, { childList: true, subtree: true });
    nameControls();
})();
