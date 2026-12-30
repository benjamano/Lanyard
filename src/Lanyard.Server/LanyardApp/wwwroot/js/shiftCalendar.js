// The My shifts calendar (ShiftCalendar.razor). The month is one stop for the Tab key; the arrow keys,
// Home and End move between its days and choose the one they land on. Blazor can't stop the page
// scrolling for some keys only, so the keys are read here and the day is pressed for real.
export function useArrowKeys(grid) {
    grid?.addEventListener('keydown', event => {
        if (event.ctrlKey || event.altKey || event.metaKey || event.shiftKey) {
            return;
        }

        const days = [...grid.querySelectorAll('button')];
        const at = days.indexOf(event.target.closest('button'));
        const to = {
            ArrowLeft: at - 1,
            ArrowRight: at + 1,
            ArrowUp: at - 7,
            ArrowDown: at + 7,
            Home: at - (at % 7),
            End: at - (at % 7) + 6
        }[event.key];

        if (at < 0 || to === undefined) {
            return;
        }

        event.preventDefault();

        if (to !== at && days[to]) {
            days[to].focus();
            days[to].click();
        }
    });
}

// The list and the calendar each have the List / Calendar switch on their own first row. After
// changing over, the keyboard carries on from the one now on screen.
export function focusViewSwitch() {
    document.querySelector('.my-shifts-view:not([hidden]) .ly-segmented--outlined button[aria-pressed="true"]')?.focus();
}
