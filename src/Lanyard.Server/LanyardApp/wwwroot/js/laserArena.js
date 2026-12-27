// Draws the Arena screen widget (RenderLaserArenaScreenWidget.razor): a live laser game, its
// result, and the Hall of Fame between games. The server works out what to show (ArenaScreenDirector)
// and calls update() with it; this file only lays it out and moves things.
//
// Sizes are in units of a 1920x1080 screen (1080x1920 when it's taller than wide, 960x540 in a small
// tile), multiplied by U. Only transform and opacity are animated, so a kiosk PC can keep up.

const instances = new WeakMap();

const RED = '#cc1b33', GREEN = '#2cc673', SOLO = '#0f6cbd', INK = '#17171c', WHITE = '#fff', DARK = '#101014';
const GREY = '#5a5a63', SOFT = '#3a3a42';
// Declared in RenderLaserArenaScreenWidget.razor.css.
const TITLE_FONT = "'Arena Title', sans-serif";

// The smallest score worth showing across a room, on a 1080-line screen.
const SMALLEST_SCORE = 44;
const LONGEST_LABEL = 18;

// ---- Small helpers ----

const fmt = n => Number(n).toLocaleString('en-GB');
const clock = t => t <= 30 ? String(Math.max(0, t)) : Math.floor(t / 60) + ':' + String(t % 60).padStart(2, '0');

// Digits in equal-width boxes, so a changing number doesn't jitter. Only ever given numbers, never
// a name: everything a person typed goes in through textContent.
const digits = s => String(s).replace(/[^0-9,:%-]/g, '').replace(/[0-9-]|[,:]/g,
    ch => `<i class="arena-${/[0-9-]/.test(ch) ? 'digit' : 'mark'}">${ch}</i>`);
const digitEms = s => [...String(s)].reduce((sum, ch) => sum + (/[0-9-]/.test(ch) ? .62 : /[,:]/.test(ch) ? .27 : .7), 0);

let measurer;
const measured = new Map();
// The width of a piece of text, in ems of the title font.
function ems(text) {
    const known = measured.get(text);
    if (known !== undefined) return known;
    measurer ??= document.createElement('canvas').getContext('2d');
    measurer.font = `600 100px ${TITLE_FONT}`;
    const width = measurer.measureText(text).width / 100;
    if (measured.size > 500) measured.clear();
    measured.set(text, width);
    return width;
}

// The text, cut with an ellipsis if it's wider than this many ems.
function clip(text, maxEms = Infinity) {
    let chars = [...text];
    if (chars.length <= LONGEST_LABEL && ems(text) <= maxEms) return text;
    chars = chars.slice(0, LONGEST_LABEL - 1);
    while (chars.length > 1 && ems(chars.join('').trimEnd() + '…') > maxEms) chars.pop();
    return chars.join('').trimEnd() + '…';
}

function add(parent, className, text) {
    const element = document.createElement('div');
    element.className = className;
    if (text != null) element.textContent = text;
    parent.append(element);
    return element;
}

function setDigits(element, value) {
    if (element.dataset.value === String(value)) return;
    element.dataset.value = value;
    element.innerHTML = digits(value);
}

function setText(element, value) {
    if (element.textContent !== value) element.textContent = value;
}

// ---- The screen ----

// The shape goes by the whole screen, so a code taking room beside the drawing doesn't turn a TV into a tile.
function build(root, whole, kept) {
    const w = root.clientWidth, h = root.clientHeight;
    const shape = whole.clientWidth / whole.clientHeight < .9 ? 'tall' : whole.clientWidth < 1000 ? 'tile' : 'wide';
    const tall = shape === 'tall', tile = shape === 'tile', k = tile ? .5 : 1;
    const U = tall ? Math.min(w / 1080, h / 1920) : tile ? Math.min(w / 960, h / 540) : Math.min(w / 1920, h / 1080);
    const W = w / U;
    let H = h / U;

    const css = (element, values) => {
        for (const key in values) element.style[key] = typeof values[key] === 'number' ? values[key] * U + 'px' : values[key];
        return element;
    };
    const move = (element, x, y, sx = 1, sy = sx, turn = 0) => {
        element.style.transform = `translate(${x * U}px, ${y * U}px) rotate(${turn}deg) scale(${sx}, ${sy})`;
    };

    root.replaceChildren();
    const stage = add(root, 'arena-stage');
    const strip = add(root, 'arena-strip');
    const stripTitle = add(strip, ''), stripNote = add(strip, 'arena-strip-note');

    const PW = tall ? W : tile ? 290 : 540, PH = () => tall ? 600 : H, pad = tile ? 24 : tall ? 56 : 50;
    const BW = Math.round(100 * U) / U; // whole pixels, so chips and columns line up when scaled

    // One set of pieces per gun, moved between the columns, the list and the podium.
    const area = add(stage, 'arena-layer'), slots = add(area, 'arena-layer arena-slots');
    const pieces = new Map();

    const panel = add(stage, 'arena-panel');
    const time = add(panel, 'arena-abs'), timeValue = add(time, ''), timeNote = add(time, 'arena-sub');
    const blocks = ['red', 'green'].map(team => {
        const block = add(panel, 'arena-block');
        const name = add(block, 'arena-abs arena-block-name');
        const mark = add(name, `arena-mark is-${team}`), word = add(name, '');
        return { block, name, mark, word, total: add(block, 'arena-abs'), x: 0, y: 0, w: 0, h: 0 };
    });

    const flood = add(stage, 'arena-flood');
    const result = add(stage, 'arena-layer arena-result');
    const resultText = add(result, 'arena-rise arena-abs'), resultNote = add(result, 'arena-rise arena-abs');
    const ready = add(stage, 'arena-layer'), idle = add(stage, 'arena-layer');

    let game = null, lastPhase = null, idleKey = null, view = kept?.view ?? null, swapTimer, bars = null;
    let order = [], places = new Map(), orderedAt = null;

    const colour = (team, m) => m.stale ? (m.solo || !team ? '#5b5b63' : team === 'red' ? '#6f4a50' : '#4d6d5c')
        : m.solo || !team ? SOLO : team === 'red' ? RED : GREEN;
    const textOn = (team, m) => m.stale || m.solo || team !== 'green' ? WHITE : DARK;

    function piecesFor(player, solo) {
        let set = pieces.get(player.gun);
        if (set) return set;
        const make = extra => add(area, 'arena-piece ' + extra);
        set = { bar: make(''), chip: make('arena-chip'), number: null, score: make(''), word: make('arena-sub arena-word'), name: make('arena-name'), hidden: true };
        set.all = [set.bar, set.chip, set.score, set.word, set.name];
        set.number = add(set.chip, '', String(player.gun));
        css(set.bar, { width: BW, height: 1000 });
        css(set.chip, { width: 2 * BW, height: 2 * BW, fontSize: 1.1 * BW });
        [set.score, set.word, set.name].forEach(e => css(e, { fontSize: 100 }));
        set.all.forEach(e => e.style.opacity = 0);
        pieces.set(player.gun, set);
        return set;
    }

    // Changes something without its transition, so a gun appears where it belongs instead of
    // flying in from the corner.
    function atOnce(set, change) {
        set.all.forEach(e => e.classList.add('is-held'));
        change();
        area.offsetWidth;
        set.all.forEach(e => e.classList.remove('is-held'));
    }

    function hide(player, solo) {
        const set = piecesFor(player, solo);
        set.hidden = true;
        set.all.forEach(e => e.style.opacity = 0);
    }

    // Puts one gun's pieces somewhere: chip at x, y, column down to base, score, and its word or name.
    function place(player, m, o) {
        const set = piecesFor(player, m.solo);
        if (set.hidden && o.opacity == null) {
            set.hidden = false;
            atOnce(set, () => place(player, m, { ...o, opacity: 0 }));
        }

        const opacity = o.opacity ?? 1, text = fmt(player.score), team = player.team;
        // Both can change during a game: a gun reported in one team first, then the other.
        const shape = m.solo || !team ? 'solo' : team;
        ['solo', 'red', 'green'].forEach(s => set.chip.classList.toggle('is-' + s, s === shape));
        set.bar.style.background = set.chip.style.background = colour(team, m);
        set.chip.style.color = textOn(team, m);
        setDigits(set.score, text);
        set.number.style.opacity = o.name ? 0 : 1;
        set.all.forEach(e => { e.style.setProperty('--delay', (o.delay || 0) + 's'); e.style.zIndex = o.layer || ''; });
        [set.bar, set.chip, set.score].forEach(e => e.style.opacity = opacity);

        const middle = o.y + o.size / 2;
        move(set.chip, o.x, o.y, o.size / (2 * BW));
        move(set.bar, o.x, middle, o.size / BW, Math.max(0, (o.base || middle) - middle) / 1000);
        const width = digitEms(text) * o.scoreSize;
        move(set.score, o.scoreX === 'centre' ? o.x + (o.size - width) / 2 : o.scoreX - width, o.scoreY, o.scoreSize / 100);

        set.word.style.opacity = o.word ? opacity : 0;
        if (o.word) {
            const word = o.word;
            setText(set.word, word.text);
            set.word.style.color = word.colour || SOFT;
            set.word.style.width = word.width ? word.width * 100 / word.size * U + 'px' : '';
            set.word.style.textAlign = word.width ? 'center' : '';
            set.word.style.setProperty('--word-delay', (o.delay || 0) + .75 + 's');
            move(set.word, word.x, word.y, word.size / 100);
        }

        set.name.style.opacity = o.name ? opacity : 0;
        if (o.name) {
            setText(set.name, o.name.text);
            set.name.style.color = o.name.colour;
            move(set.name, o.name.x, o.name.y, o.name.size / 100, undefined, o.name.turn || 0);
        }
    }

    function rankLabel(text, x, y, size, width, align) {
        const label = add(slots, 'arena-abs arena-sub arena-rank', text);
        css(label, { left: x, top: y, fontSize: size, width, textAlign: align });
    }

    // How many columns fit before their scores get too small to read; more players than that get the list.
    const smallest = SMALLEST_SCORE / (tile ? U : 1);
    const scoreEms = 2.75;
    const left = tall ? 36 : PW + (tile ? 18 : 26), across = W - left - (tall ? 36 : tile ? 14 : 26);
    const fits = Math.max(3, Math.floor(across / (smallest * scoreEms * 1.06)));

    function columns(m, players) {
        if (!players.length) return;
        const top = tall ? PH() + 24 : tile ? 14 : 28, bottom = H - (tall ? 24 : tile ? 8 : 16);
        const pitch = across / Math.max(players.length, 4), size = Math.min(pitch * .88, tile ? 150 : 290), step = Math.min(pitch, size * 1.14);
        const widest = Math.max(scoreEms, ...players.map(p => digitEms(fmt(p.score))));
        const scoreSize = Math.min(step / (widest * 1.06), tile ? 60 : 112);
        const rankSize = Math.max(Math.min(size * .3, tile ? 30 : 52), tile ? 20 : 34);
        const base = bottom - rankSize * 1.5, room = base - top - scoreSize * 1.2;

        // Names go across the top of the column if they're readable there, otherwise all of them run
        // up inside it, and every column is made tall enough for the longest.
        const labels = new Map(players.filter(p => p.named).map(p => [p.gun, clip(p.label)]));
        const longest = Math.max(0, ...[...labels.values()].map(ems));
        const flat = Math.min(size * .5, size * .88 / (longest || 1)), upright = flat < smallest * .9;
        const nameSize = upright ? Math.min(size * .5, room * .5 / longest) : flat;
        const extra = longest && upright ? Math.max(0, longest * nameSize + size * .3 - size) : 0;

        const elapsed = m.total - m.time;
        const grown = m.phase !== 'game' || !m.total ? 1 : elapsed < 60 ? .12 + .5 * elapsed / 60 : .62 + .38 * (1 - m.time / m.total);
        const perPoint = (room - size - extra) / Math.max(1, ...players.map(p => p.score));

        players.forEach((p, i) => {
            const x = left + (across - players.length * step) / 2 + i * step + (step - size) / 2;
            const y = base - size - extra - Math.max(0, p.score) * perPoint * grown;
            const label = labels.get(p.gun), length = label ? ems(label) * nameSize : 0;
            place(p, m, {
                x, y, size, base, scoreSize, scoreX: 'centre', scoreY: y - scoreSize * 1.12,
                name: label && {
                    text: label, size: nameSize, colour: textOn(p.team, m), turn: upright ? -90 : 0,
                    x: upright ? x + (size - nameSize) / 2 : x + (size - length) / 2,
                    y: upright ? y + size * .15 + length : y + (size - nameSize) / 2,
                },
            });
            rankLabel(places.get(p.gun), x, base + rankSize * .32, rankSize, size, 'center');
        });
    }

    function list(m, players) {
        const count = players.length;
        if (!count) return;
        const anyNamed = players.some(p => p.named);
        const x0 = tall ? 56 : PW + (tile ? 24 : 60), top = tall ? PH() + 30 : tile ? 18 : 30;
        const width = W - x0 - (tall ? 56 : tile ? 24 : 56), height = H - (tile ? 14 : 26) - top;
        const inColumns = count > (tall ? anyNamed ? 16 : 12 : tile ? 5 : 10) ? 2 : 1, per = Math.ceil(count / inColumns);
        const gap = tall ? 64 : 104 * k, columnWidth = (width - (inColumns - 1) * gap) / inColumns;
        const row = Math.min(height / per, tile ? 100 : tall ? 150 : 200);

        // rank, chip and gaps, then the label, then the score
        const score = Math.max(scoreEms, ...players.map(p => digitEms(fmt(p.score)))), nameScale = .7;
        const longest = Math.max(...players.map(p => ems(clip(p.label))));
        const size = !anyNamed ? Math.min(row * .64, columnWidth / (inColumns > 1 ? 7.5 : 8.5))
            : Math.min(row * .64, Math.max(columnWidth / (3.15 + score + longest * nameScale), Math.min(smallest, columnWidth / 8)));
        const labelRoom = (columnWidth / size - 3.15 - score) / nameScale + .01;

        players.forEach((p, i) => {
            const x = x0 + Math.floor(i / per) * (columnWidth + gap), y = top + (i % per) * row, chip = Math.min(row * .84, size * 1.36);
            const textX = x + size * 1.02 + chip + size * .4;
            rankLabel(places.get(p.gun), x, y + (row - size * .62) / 2, size * .62, size, 'left');
            place(p, m, {
                x: x + size * 1.02, y: y + (row - chip) / 2, size: chip, scoreSize: size, scoreX: x + columnWidth, scoreY: y + (row - size) / 2,
                word: !anyNamed && !m.solo && p.team && (!tall || inColumns === 1)
                    ? { text: p.team === 'red' ? 'Red' : 'Green', x: textX, y: y + (row - size * .54) / 2, size: size * .54 } : null,
                name: anyNamed ? { text: clip(p.label, labelRoom), x: textX, y: y + (row - size * nameScale) / 2, size: size * nameScale, colour: INK } : null,
            });
        });
    }

    function podium(m) {
        const wide = tall ? 300 : tile ? 230 : 440, gap = tile ? 16 : 36, scoreSize = wide * .3;
        const xs = [(W - wide) / 2, (W - wide) / 2 - wide - gap, (W - wide) / 2 + wide + gap], heights = [.8, .66, .55];
        m.players.slice(3).forEach(p => atOnce(piecesFor(p, m.solo), () => hide(p, m.solo)));
        m.players.slice(0, 3).forEach((p, i) => {
            const set = piecesFor(p, m.solo), y = H - H * heights[i] * (tall ? .82 : 1), team = p.team === 'red' ? 'Red' : 'Green';
            const label = p.named ? clip(p.label) : null, nameSize = label ? Math.min(wide * .34, wide * .86 / ems(label)) : 0;
            const at = top => ({
                x: xs[i], y: top, size: wide, base: H + 2, scoreSize, scoreX: 'centre', scoreY: top - scoreSize * 1.12, layer: 2,
                name: label && { text: label, size: nameSize, colour: textOn(p.team, m), x: xs[i] + (wide - ems(label) * nameSize) / 2, y: top + (wide - nameSize) / 2 },
            });
            const below = H + wide * .4;
            set.hidden = false;
            if (lastPhase !== 'podium') atOnce(set, () => { place(p, m, { ...at(below), base: H + wide * 2, opacity: 1 }); set.word.style.opacity = 0; });
            const text = m.solo || !p.team ? (label ? null : p.label) : label ? team : `${p.label}, ${team}`;
            place(p, m, {
                ...at(y), delay: (Math.min(3, m.players.length) - 1 - i) * 1.3 + .25,
                word: text && { text, colour: textOn(p.team, m), size: wide * (tall ? .15 : .13), width: wide, x: xs[i], y: y + wide * 1.06 },
            });
            set.word.style.zIndex = 3;
        });
    }

    function drawPlayers(m, players) {
        slots.replaceChildren();
        const shown = tile && (view === 'list' || players.length > fits) ? players.slice(0, view === 'list' ? 5 : fits) : players;
        (view === 'list' ? list : columns)(m, shown);
        m.players.forEach(p => shown.includes(p) || hide(p, m.solo));
    }

    // Guns only turn up as they score, so a game opens in columns and can change to the list once,
    // never back. After the first minute, two late guns are squeezed in rather than changing over.
    function settle(m, count) {
        const limit = m.total - m.time < 60 ? fits : fits + 2;
        if (!view) view = count > fits ? 'list' : 'columns';
        else if (view === 'columns' && count > limit) view = 'list';
        return view;
    }

    function drawPanel(m) {
        const scores = m.phase === 'scores', shown = m.phase === 'game' || m.phase === 'winner' || scores;
        panel.style.transform = shown ? 'none' : tall ? 'translateY(-101%)' : 'translateX(-101%)';
        panel.style.visibility = shown ? '' : 'hidden';
        css(panel, { width: PW, height: PH() });

        const known = m.timed && !m.stale;
        const last30 = m.phase === 'game' && m.time <= 30 && known, big = (last30 || m.phase === 'winner') && !tall && !tile;
        const left = known || m.phase === 'winner' ? clock(m.time) : '-:--';
        if (scores) { delete timeValue.dataset.value; setText(timeValue, 'Final'); }
        else setDigits(timeValue, left);
        setText(timeNote, last30 || m.phase === 'winner' ? '' : (scores ? m.result : m.mode) || '');
        const top = tall ? 290 : tile ? 168 : 330, noteSize = tile ? 24 : 42;
        css(time, { left: pad, top: tile ? 24 : tall ? 40 : big ? 16 : 50 });
        // From 10 minutes the clock has a digit more, and at full size that one runs off the panel.
        css(timeValue, { fontSize: scores ? (tile ? 92 : 168) : Math.min(big ? 300 : tile ? 100 : tall ? 172 : 190, (PW - pad * 1.5) / digitEms(left)) });
        css(timeNote, { fontSize: Math.min(noteSize, noteSize * (PW - pad * 1.5) / (Math.max(1, ems(timeNote.textContent) * 1.08) * noteSize)), marginTop: tile ? 8 : 18 });

        blocks.forEach((b, i) => {
            const team = i ? 'green' : 'red';
            b.block.style.display = m.solo && i ? 'none' : '';
            if (m.solo && i) return;
            b.w = m.solo ? PW : tall ? PW / 2 : PW;
            b.h = m.solo ? PH() - top : tall ? PH() - top : (H - top) / 2;
            b.x = tall && i ? PW / 2 : 0;
            b.y = top + (tall || m.solo ? 0 : i * b.h);
            css(b.block, { width: b.w, height: b.h + 4, background: colour(team, m), color: textOn(team, m) });
            move(b.block, b.x, b.y);
            const best = m.players[0], up = m.solo ? (tall ? 1.25 : 1.6) : 1, size = (tile ? 36 : 66) * up;
            const total = m.solo ? (best ? fmt(best.score) : '') : fmt(m[team]);
            const label = m.solo ? (best ? clip(best.label) : '') : i ? 'Green' : 'Red';
            b.mark.style.display = m.solo ? 'none' : '';
            setText(b.word, label);
            setDigits(b.total, total);
            css(b.name, { left: pad, top: tile ? 20 : 38, fontSize: Math.min(size, m.solo && label ? (b.w - pad * 2) / ems(label) : size) });
            css(b.total, { left: pad - 4, top: (tile ? 20 : 38) + size * 1.2, fontSize: Math.min(tile ? 100 : m.solo ? (tall ? 150 : 210) : 180, (b.w - pad * 1.6) / (digitEms(total) || 1)) });
        });
    }

    // The winner's block grows to fill the screen, then slides off for the top three.
    function drawFlood(m) {
        const block = blocks[m.winner === 'green' ? 1 : 0];
        const fill = !m.winner ? INK : m.winner === 'red' ? RED : m.winner === 'green' ? GREEN : SOLO;
        if (m.phase === 'game') {
            flood.style.background = fill;
            flood.style.transform = m.winner ? `translate(${block.x * U}px, ${block.y * U}px) scale(${block.w / W}, ${block.h / H})` : `scale(${PW / W}, ${(tile ? 168 : tall ? 290 : 330) / H})`;
        } else if (m.phase === 'winner') {
            flood.style.background = fill;
            flood.style.transform = 'none';
        } else if (m.phase === 'podium') {
            flood.style.transform = 'translateY(-101%)';
        }
    }

    function drawResult(m) {
        result.style.visibility = m.phase === 'winner' ? '' : 'hidden';
        if (m.phase !== 'winner') { result.classList.remove('is-on'); return; }

        const lines = tall ? m.result.split(/ (?=wins$)/) : [m.result], note = tall ? 70 : tile ? 52 : 108;
        const size = Math.min((W - 2 * pad) / Math.max(...lines.map(ems)) * .98, H * (tall ? .3 : .46));
        const key = m.result + '|' + m.red + '|' + m.green + '|' + (m.solo && m.players[0]?.score);
        if (result.dataset.key === key && lastPhase === 'winner') return;
        const again = lastPhase === 'winner';
        result.dataset.key = key;
        result.style.color = m.winner === 'green' ? DARK : WHITE;

        const text = add(resultText, '');
        resultText.replaceChildren(text);
        lines.forEach(line => add(text, '', line));
        const totals = add(resultNote, '');
        resultNote.replaceChildren(totals);
        const total = (word, value) => { const part = add(totals, 'arena-total', word); add(part, '').innerHTML = digits(fmt(value)); };
        if (m.solo) { if (m.players[0]) total('', m.players[0].score); }
        else { total('Red', m.red); total('Green', m.green); }

        css(resultText, { left: pad, bottom: pad + note * 1.6, fontSize: size });
        css(resultNote, { left: pad + 4, bottom: pad * .8, fontSize: note });
        text.style.setProperty('--delay', '.95s');
        totals.style.setProperty('--delay', '1.45s');
        if (again) return;
        result.classList.remove('is-on');
        result.offsetWidth;
        result.classList.add('is-on');
    }

    function drawIdle(m) {
        const data = m.idle;
        if (m.phase !== 'idle' || !data) { idleKey = null; bars = null; idle.replaceChildren(); return; }
        const key = JSON.stringify([data, m.brand]);
        if (key === idleKey) return;
        const page = data.page, hall = page === 'scores' || page === 'accuracy', keep = hall && bars && idleKey;
        idleKey = key;
        if (keep) [...idle.children].forEach(e => bars.includes(e) || e.remove());
        else { idle.replaceChildren(); bars = null; }

        const text = (parent, value, x, y, size, className = '') => css(add(parent, 'arena-abs ' + className, value), { left: x, top: y, fontSize: size });
        const fade = element => { element.classList.add('arena-fade'); element.offsetWidth; element.classList.add('is-on'); };
        const full = page === 'quiet' || page === 'empty', topHeight = tall ? 430 : H;
        const side = add(idle, 'arena-abs arena-side');
        css(side, full ? { left: 0, top: 0, width: W, height: H * .6 } : { left: 0, top: 0, width: PW, height: topHeight });
        side.style.background = m.brand;
        side.style.color = m.onBrand;

        const venue = (x, max, bottom) => {
            const name = clip(data.venue || '', Infinity), element = add(side, 'arena-abs', name);
            return css(element, { left: x, bottom, fontSize: Math.min(max, (full ? W - 2 * pad : PW - 1.6 * pad) / (ems(name) || 1)) });
        };

        if (!full) {
            const title = page === 'next' ? ['Next'] : tall ? ['Hall of Fame'] : ['Hall', 'of Fame'];
            const size = Math.min(tall ? 140 : 136 * k, (PW - 1.6 * pad) / Math.max(...title.map(ems)));
            const heading = css(add(side, 'arena-abs'), { left: pad, top: pad * .8, fontSize: size });
            title.forEach(line => add(heading, '', line));
            if (hall) {
                const note = text(side, null, pad, pad * .8 + (tall ? 160 : 304) * k, 50 * k, 'arena-sub arena-two-lines');
                add(note, '', page === 'scores' ? 'Top scores' : 'Best accuracy');
                add(note, '', data.period);
            }
            if (!tall) venue(pad, 60 * k, pad * .8);
        }

        if (hall) drawHall(m, data, page, keep, topHeight, fade);

        if (page === 'next') {
            const x = tall ? 56 : PW + 60 * k, rowHeight = (H - (tall ? topHeight : 0)) / 3;
            data.next.slice(0, 3).forEach((party, i) => {
                const row = css(add(idle, 'arena-abs arena-row' + (i ? ' has-line' : '')), { left: x, right: tile ? 24 : 56, top: (tall ? topHeight : 0) + i * rowHeight, height: rowHeight });
                const at = css(add(row, 'arena-row-time'), { fontSize: (tall ? 140 : 176) * k, width: (tall ? 430 : 530) * k });
                at.innerHTML = digits(party.time);
                const about = add(row, 'arena-row-text');
                css(add(about, 'arena-ellipsis', party.what), { fontSize: (tall ? 58 : 74) * k });
                if (party.room) css(add(about, 'arena-ellipsis arena-sub', party.room), { fontSize: 44 * k, marginTop: 22 * k });
                fade(row);
            });
        }

        if (page === 'quiet') {
            venue(pad - 8 * k, (tall ? 250 : 420) * k, 50 * k);
            let y = H * .6 + 64 * k;
            if (data.open) {
                const size = Math.min((tall ? 68 : 104) * k, (W - 2 * pad) / ems(data.open));
                text(idle, data.open, pad, y, size);
                y += 166 * k;
            }
            const next = data.next[0];
            if (next) {
                text(idle, 'Next: ' + next.time, pad, y, 68 * k);
                css(text(idle, [next.what, next.room].filter(Boolean).join(', '), pad, y + 90 * k, 46 * k, 'arena-sub arena-ellipsis'), { maxWidth: W - 2 * pad });
            }
        }

        if (page === 'empty') {
            text(side, 'Hall of Fame', pad, pad * .8, 148 * k);
            text(side, 'Top scores ' + data.period, pad, pad * .8 + 170 * k, 54 * k, 'arena-sub');
            text(idle, 'No scores yet', pad - 6, H * .6 + 90 * k, (tall ? 150 : 230) * k);
        }
    }

    // The best eight. The podium is in ink, so a record can't be taken for a team.
    function drawHall(m, data, page, keep, topHeight, fade) {
        const entries = page === 'scores' ? data.scores : data.accuracy, shown = page === 'scores' ? e => fmt(e.value) : e => e.value + '%';
        const x = tall ? 56 : PW + (tile ? 24 : 48), width = tall ? W - 112 : tile ? W - PW - 48 : 690, gap = tile ? 12 : 18, bar = (width - 2 * gap) / 3;
        const bottom = tall ? H - 740 : H, room = bottom - (tall ? topHeight : 0);
        const xs = [x + bar + gap, x, x + 2 * (bar + gap)], heights = page === 'scores' ? [.8, .68, .58] : [.8, .64, .55];
        bars ??= [0, 1, 2].map(() => add(idle, 'arena-hall-bar'));

        // Named guns: across the bar if that's readable, otherwise up it.
        const names = entries.slice(0, 3).filter(e => e.named).map(e => clip(e.label)), longest = Math.max(.1, ...names.map(ems));
        const flat = Math.min(bar * .34, bar * .88 / longest), tallest = room * Math.min(...heights.slice(0, entries.length)) * (tall ? .94 : 1);
        // What's written on a bar is sized to fit the shortest one.
        const unit = Math.min(bar, tallest / 1.3);
        const up = Math.min(bar * .42, (tallest - bar * .62) / longest), upright = flat < 44 * k && up > flat * 1.2;

        bars.forEach((element, i) => {
            const entry = entries[i], before = Number(element.dataset.height || 0), height = entry ? room * heights[i] * (tall ? .94 : 1) : 0;
            css(element, { left: xs[i], width: bar, height: room, bottom: H - bottom, background: ['#17171c', '#3a3a44', '#565662'][i] });
            element.dataset.height = height;
            element.offsetWidth;
            element.style.transform = `scaleY(${height / room})`;
            if (!entry) return;

            const box = css(add(idle, 'arena-abs arena-hall-box'), { left: xs[i], width: bar, top: bottom - height });
            box.style.transform = `translateY(${(height - before) * U}px)`;
            const text = shown(entry), size = Math.min(bar * .4, bar * .94 / digitEms(text), (room - room * heights[0] * (tall ? .94 : 1)) / 1.15);
            css(add(box, 'arena-hall-value'), { fontSize: size, marginBottom: size * .12 }).innerHTML = digits(text);
            const about = css(add(box, 'arena-hall-about'), { paddingTop: unit * .14 });
            if (!entry.named) {
                css(add(about, 'arena-sub', 'Gun'), { fontSize: unit * .15 });
                css(add(about, '', String(entry.gun)), { fontSize: unit * .5 });
            } else if (upright) {
                const slot = css(add(about, 'arena-hall-upright'), { height: ems(clip(entry.label)) * up, fontSize: up });
                add(slot, '', clip(entry.label));
            } else {
                css(add(about, '', clip(entry.label, bar * .92 / flat)), { fontSize: flat, paddingTop: unit * .16, paddingBottom: unit * .12 });
            }
            const when = css(add(about, 'arena-sub arena-two-lines'), { fontSize: unit * .135, marginTop: unit * .08 });
            entry.when.forEach(line => add(when, '', line));
            box.offsetWidth;
            box.classList.add('is-on');
            box.style.transform = 'none';
        });

        if (tile) return;
        const rowsTop = tall ? bottom + 20 : 26, rowX = tall ? 56 : x + width + 56, rowWidth = W - rowX - (tall ? 56 : 48), rowHeight = (H - rowsTop - (tall ? 20 : 26)) / 5;
        entries.slice(3, 8).forEach((entry, i) => {
            const row = css(add(idle, 'arena-abs arena-row' + (i || tall ? ' has-line' : '')), { left: rowX, top: rowsTop + i * rowHeight, width: rowWidth, height: rowHeight });
            css(add(row, 'arena-sub arena-rank', String(i + 4)), { fontSize: 40, width: 58 });
            const about = add(row, 'arena-row-text'), size = tall ? 74 : 78, when = entry.when.join(' ');
            const value = parent => { css(add(parent, 'arena-row-value'), { fontSize: size * (tall ? 1.1 : 1) }).innerHTML = digits(shown(entry)); };
            if (tall) css(add(about, 'arena-ellipsis', entry.label), { fontSize: size });
            else value(about);
            css(add(about, 'arena-sub arena-ellipsis', tall ? when : `${entry.label}, ${entry.whenShort}`), { fontSize: 36, marginTop: 16 });
            if (tall) value(row);
            fade(row);
        });
    }

    function drawStrip(m) {
        const shown = m.replay || m.stale, height = shown ? (tile ? 48 : 80) : 0;
        strip.style.display = shown ? '' : 'none';
        css(strip, { height, fontSize: height * .5, gap: height * .4, padding: `0 ${(tile ? 32 : 64) * U}px` });
        setText(stripTitle, m.replay ? 'Replay' : 'Live scores unavailable');
        setText(stripNote, m.replay ? 'Not a real game' : m.lastUpdate ? `Last update ${m.lastUpdate}` : '');
        stage.style.bottom = height * U + 'px';
        const changed = H !== h / U - height;
        H = h / U - height;
        return changed;
    }

    function draw(m) {
        if (drawStrip(m)) idleKey = null;
        if (m.game !== game) {
            if (game !== null || (kept?.game ?? m.game) !== m.game) view = null;
            game = m.game;
            pieces.forEach(set => set.all.forEach(e => e.remove()));
            pieces.clear();
            order = [];
            places = new Map();
            orderedAt = null;
        }

        stage.dataset.phase = m.phase;
        stage.style.background = m.phase === 'ready' ? INK : WHITE;
        area.style.visibility = m.phase === 'ready' || m.phase === 'idle' ? 'hidden' : '';
        if (m.phase === 'scores' && lastPhase !== 'scores') {
            slots.classList.add('is-off');
            slots.offsetWidth;
            requestAnimationFrame(() => slots.classList.remove('is-off'));
        }
        drawPanel(m);
        const current = new Map(m.players.map(p => [p.gun, p]));
        pieces.forEach((set, gun) => {
            if (current.has(gun)) return;
            set.hidden = true;
            set.all.forEach(e => e.style.opacity = 0);
        });

        if (m.phase === 'game') {
            // Places change at most once a second (every other second in the list), so a close pair
            // doesn't flicker. The number shown is the place each gun had when it was put there.
            if (orderedAt === null || m.stale || (orderedAt !== m.time && (view !== 'list' || m.time % 2 === 0))) {
                order = m.players.map(p => p.gun);
                orderedAt = m.time;
                places = new Map(m.players.map(p => [p.gun, p.rank]));
            }
            for (const p of m.players) if (!places.has(p.gun)) { order.push(p.gun); places.set(p.gun, p.rank); }
            const before = view;
            settle(m, m.players.length);
            if (before && before !== view) {
                stage.dataset.swap = '1';
                clearTimeout(swapTimer);
                swapTimer = setTimeout(() => delete stage.dataset.swap, 1200);
            }
            drawPlayers(m, order.map(gun => current.get(gun)).filter(Boolean));
        } else if (m.phase === 'winner' || m.phase === 'podium' || m.phase === 'scores') {
            orderedAt = null;
            places = new Map(m.players.map(p => [p.gun, p.rank]));
            if (m.phase === 'winner') { settle(m, m.players.length); drawPlayers(m, m.players); }
            else if (m.phase === 'podium') { slots.replaceChildren(); podium(m); }
            else {
                slots.replaceChildren();
                const shown = tile ? m.players.slice(0, 5) : m.players;
                if (lastPhase !== 'scores') m.players.forEach(p => { const set = piecesFor(p, m.solo); atOnce(set, () => { set.word.style.opacity = 0; set.name.style.opacity = 0; }); });
                list(m, shown);
                m.players.forEach(p => shown.includes(p) || hide(p, m.solo));
            }
        }

        drawFlood(m);
        drawResult(m);
        ready.replaceChildren();
        if (m.phase === 'ready') css(add(ready, 'arena-abs', 'Get ready'), { left: pad, bottom: pad, fontSize: Math.min(W * .19, H * .4), color: WHITE });
        drawIdle(m);
        lastPhase = m.phase;
    }

    return { draw, keep: () => ({ view, game: game ?? kept?.game }), stop: () => clearTimeout(swapTimer) };
}

// ---- The code to scan ----

// The smallest screen, on its shorter side, where a code beside the Hall of Fame is worth scanning.
const SMALLEST_FOR_CODE = 600;

// The code sits next to the screen's own drawing, in .arena-frame, and takes room from it. Returns
// whether that room changed, as the screen then has to be laid out again.
function placeCode(root, state) {
    const m = state.last, w = root.clientWidth, h = root.clientHeight, tall = w / h < .9;
    const place = !m?.code ? '' : m.phase === 'code' ? 'full' : m.phase === 'idle' && Math.min(w, h) >= SMALLEST_FOR_CODE ? 'side' : '';
    const unit = tall ? Math.min(w / 1080, h / 1920) : Math.min(w / 1920, h / 1080);
    const key = place && JSON.stringify([place, w, h, m.code, m.phase === 'code' ? [m.result, m.winner] : '']);
    if (key === state.codeKey) return false;

    state.codeKey = key;
    state.code?.remove();
    state.code = null;
    if (place) {
        const code = state.code = add(root, `arena-code is-${place}${tall ? ' is-tall' : ''}`);
        code.style.setProperty('--u', unit + 'px');
        const text = add(code, 'arena-code-text');
        add(text, 'arena-code-title', 'Scan for your score');
        add(text, 'arena-code-time', m.code.time + ' game');
        if (place === 'full') {
            const band = add(text, 'arena-code-result', m.result);
            band.style.background = m.winner === 'red' ? RED : m.winner === 'green' ? GREEN : m.winner === 'solo' ? SOLO : SOFT;
            band.style.color = m.winner === 'green' ? DARK : WHITE;
        }
        const image = document.createElement('img');
        image.src = m.code.image;
        image.alt = '';
        add(code, 'arena-code-image').append(image);
    }

    const room = place === 'side' ? (tall ? 500 : 520) * unit : 0, was = state.room;
    state.room = room;
    state.frame.style.right = tall ? 0 : room + 'px';
    state.frame.style.bottom = tall ? room + 'px' : 0;
    return was !== room;
}

// What a screen reader is told; the drawing itself is hidden from it.
function describe(m) {
    if (m.phase === 'ready') return 'Get ready';
    if (m.phase === 'code') return 'Scan for your score';
    if (m.phase === 'idle') return m.idle?.page === 'next' ? 'Next parties' : m.idle?.page === 'quiet' ? m.idle.venue : 'Hall of Fame';
    if (m.phase === 'game') return m.stale ? 'Live scores unavailable' : m.replay ? 'Replay, not a real game' : 'Laser game in progress';
    return m.result;
}

export async function start(root) {
    try {
        await Promise.all([document.fonts.load(`600 100px ${TITLE_FONT}`), document.fonts.load("600 100px 'Arena Text'")]);
    } catch { /* drawn in the fallback font */ }

    // Called again when the first call's answer never got back.
    if (instances.has(root)) return;

    const state = { screen: null, last: null, seen: 0, frame: add(root, 'arena-frame'), code: null, codeKey: '', room: 0 };

    // The code covers everything while it fills the screen, so there's nothing under it to draw.
    state.draw = () => { if (state.last && state.last.phase !== 'code') state.screen?.draw(state.last); };

    const rebuild = state.rebuild = () => {
        if (!root.clientWidth || !root.clientHeight) return;
        const kept = state.screen?.keep();
        state.screen?.stop();
        root.classList.add('is-still');
        placeCode(root, state);
        state.screen = build(state.frame, root, kept);
        state.draw();
        requestAnimationFrame(() => requestAnimationFrame(() => root.classList.remove('is-still')));
    };

    let size = '';
    state.resize = new ResizeObserver(() => {
        const now = root.clientWidth + 'x' + root.clientHeight;
        if (now === size) return;
        size = now;
        clearTimeout(state.resizeTimer);
        state.resizeTimer = setTimeout(rebuild, state.screen ? 150 : 0);
    });
    state.resize.observe(root);

    // The server marks scores as out of date itself, but can't when it's the server that has gone.
    state.watch = setInterval(() => {
        if (state.last?.phase === 'game' && !state.last.stale && Date.now() - state.seen > 20000) {
            state.last = { ...state.last, stale: true };
            root.setAttribute('aria-label', describe(state.last));
            state.draw();
        }
    }, 5000);

    instances.set(root, state);
}

export function update(root, view) {
    const state = instances.get(root);
    if (!state) return;
    state.last = view;
    state.seen = Date.now();
    root.setAttribute('aria-label', describe(view));
    // Before the first layout there's nothing to draw on; rebuild() draws the latest view itself.
    if (!state.screen) return;
    if (placeCode(root, state)) state.rebuild();
    else state.draw();
}

export function stop(root) {
    const state = instances.get(root);
    if (!state) return;
    state.resize.disconnect();
    clearInterval(state.watch);
    clearTimeout(state.resizeTimer);
    state.screen?.stop();
    root.replaceChildren();
    instances.delete(root);
}
