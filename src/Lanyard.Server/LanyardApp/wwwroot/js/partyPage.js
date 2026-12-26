// A party's parent page (PartyPages/ParentPage.razor). Everything here is an extra: without it the
// numbers are typed, the allergy box is always there, and the invitation is opened and copied by hand.
(() => {
    for (const step of document.querySelectorAll('[data-step]')) {
        const input = step.querySelector('input');
        const buttons = [...step.querySelectorAll('button')];
        const value = () => Number.parseInt(input.value, 10) || 0;
        const update = () => {
            for (const button of buttons) {
                button.disabled = Number(button.dataset.by) < 0 ? value() <= Number(input.min) : value() >= Number(input.max);
            }
        };

        for (const button of buttons) {
            button.hidden = false;
            button.addEventListener('click', () => {
                input.value = Math.min(Number(input.max), Math.max(Number(input.min), value() + Number(button.dataset.by)));
                update();
            });
        }

        input.addEventListener('input', update);
        update();
    }

    const allergies = document.querySelector('[data-allergies]');

    if (allergies) {
        const update = () => {
            allergies.hidden = document.querySelector('input[name="allergies"]:checked')?.value !== 'yes';
        };

        document.querySelectorAll('input[name="allergies"]').forEach(x => x.addEventListener('change', update));
        update();
    }

    const share = document.querySelector('[data-share]');

    if (share && (navigator.share || navigator.clipboard)) {
        const label = share.querySelector('span');
        const url = new URL(share.dataset.share, location.href).href;
        const wording = label.textContent;
        let reset;

        if (!navigator.share) {
            label.textContent = 'Copy invitation link';
        }

        const idle = label.textContent || wording;
        share.hidden = false;
        share.addEventListener('click', async () => {
            try {
                if (navigator.share) {
                    await navigator.share({ url });
                    return;
                }

                await navigator.clipboard.writeText(url);
                label.textContent = 'Link copied';
            } catch (error) {
                if (error.name === 'AbortError') {
                    return;
                }

                label.textContent = 'Couldn’t share. Open the invitation below.';
            }

            clearTimeout(reset);
            reset = setTimeout(() => { label.textContent = idle; }, 3000);
        });
    }
})();
