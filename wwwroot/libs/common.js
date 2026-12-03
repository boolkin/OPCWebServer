/* ============================================================
   Общее ядро дашборда.
   Используется и просмотром (viewer.js), и редактором (editor.js).
   Здесь: состояние, тема, отрисовка блоков/виджетов, опрос сервера.
   Страницы добавляют только своё поведение через state.onBlockRendered.
   ============================================================ */

var GRID = 5;

var state = {
    blocks: [],
    opcData: [],
    index: {},          // addr -> последний элемент данных
    knownAddrs: {},     // addr -> true
    els: {},            // widgetId -> { root, label, value, ... }
    serverUrl: '',
    pollInterval: 1000,
    pollTimer: null,
    pollingEnabled: false,
    lastPollOk: false,
    lastPollError: '',
    health: null,
    appName: '',
    interactive: false,
    onBlockRendered: null,
    nextBlockId: 1,
    nextWidgetId: 1
};

var canvas = document.getElementById('dashboard-canvas');

/* ============================================================
   ТЕМА
   ============================================================ */
function toggleTheme() {
    var next = document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
    document.documentElement.setAttribute('data-theme', next);
    try { localStorage.setItem('dashboard-theme', next); } catch (e) { }
    updateThemeIcon(next);
}

function updateThemeIcon(theme) {
    var icon = document.getElementById('theme-icon');
    if (!icon) return;
    var use = icon.querySelector('use');
    if (use) use.setAttribute('href', theme === 'dark' ? '#icon-sun' : '#icon-moon');
}

(function initTheme() {
    var saved = 'dark';
    try { saved = localStorage.getItem('dashboard-theme') || 'dark'; } catch (e) { }
    document.documentElement.setAttribute('data-theme', saved);
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { updateThemeIcon(saved); });
    } else {
        updateThemeIcon(saved);
    }
})();

/* ============================================================
   УТИЛИТЫ
   ============================================================ */
function snap(value) {
    return Math.round(value / GRID) * GRID;
}

function toast(message, type) {
    var container = document.getElementById('toast-container');
    if (!container) return;

    var item = document.createElement('div');
    item.className = 'toast toast-' + (type || 'info');
    item.textContent = message;
    container.appendChild(item);

    setTimeout(function () {
        if (item.parentNode) item.parentNode.removeChild(item);
    }, 3000);
}

function formatNum(value, precision) {
    if (typeof value === 'number') {
        if (precision === 0 || precision == null) return String(Math.round(value));
        return value.toFixed(precision);
    }
    return String(value != null ? value : '---');
}

function shortUrl(url) {
    return String(url || '').replace(/^https?:\/\//, '');
}

/** База API: .../api (из адреса источника) или относительный /api. */
function apiBase() {
    var url = state.serverUrl;
    if (url) return url.replace(/\/[^/]*$/, '');
    return 'api';
}

/**
 * Если дашборд открыт с другого компьютера, адрес 127.0.0.1/localhost
 * указывает в никуда. Когда страница и API отдаёт один и тот же сервер
 * (совпадает порт), подставляем адрес, по которому открыта страница.
 */
function resolveServerUrl(url) {
    if (!url) return url;

    var match = /^(https?):\/\/([^\/]+)(\/.*)?$/i.exec(url);
    if (!match) return url;

    var host = match[2];
    var hostName = host.split(':')[0].toLowerCase();
    var isLoopback = hostName === '127.0.0.1' || hostName === 'localhost' || hostName === '::1';

    var pageHost = String(location.hostname || '').toLowerCase();
    var pageIsLoopback = (pageHost === '127.0.0.1' || pageHost === 'localhost' ||
                          pageHost === '::1' || pageHost === '');
    if (!isLoopback || pageIsLoopback) return url;

    var apiPort = host.split(':')[1] || (match[1].toLowerCase() === 'https' ? '443' : '80');
    var pagePort = location.port || (location.protocol === 'https:' ? '443' : '80');
    if (apiPort !== pagePort) return url; // API на другом порту — не трогаем

    return match[1] + '://' + location.host + (match[3] || '/');
}

function authToken() {
    try { return sessionStorage.getItem('dashboard-token') || ''; } catch (e) { return ''; }
}

function setAuthToken(token) {
    try {
        if (token) sessionStorage.setItem('dashboard-token', token);
        else sessionStorage.removeItem('dashboard-token');
    } catch (e) { }
}

function findBlock(blockId) {
    for (var i = 0; i < state.blocks.length; i++) {
        if (state.blocks[i].id === blockId) return state.blocks[i];
    }
    return null;
}

function findWidget(block, widgetId) {
    if (!block) return null;
    for (var i = 0; i < block.widgets.length; i++) {
        if (block.widgets[i].id === widgetId) return block.widgets[i];
    }
    return null;
}

/* ============================================================
   КОНФИГУРАЦИЯ
   ============================================================ */
function genBlockId() { return 'block-' + (state.nextBlockId++); }
function genWidgetId() { return 'widget-' + (state.nextWidgetId++); }

function normalizeWidget(source) {
    return {
        id: source.id || genWidgetId(),
        type: source.type || 'value',
        addr: source.addr || '',
        label: source.label || '',
        units: source.units || '',
        addr2: source.addr2 || '',
        units2: source.units2 || '',
        sep: source.sep || '/',
        precision: source.precision != null ? source.precision : 0
    };
}

function normalizeBlock(source) {
    var widgets = [];
    var sourceWidgets = source.widgets || [];
    for (var i = 0; i < sourceWidgets.length; i++) widgets.push(normalizeWidget(sourceWidgets[i]));

    return {
        id: source.id || genBlockId(),
        title: source.title || 'Без названия',
        headerColor: source.headerColor || null,
        bodyColor: source.bodyColor || null,
        x: snap(source.x != null ? source.x : 40),
        y: snap(source.y != null ? source.y : 40),
        w: snap(source.w || 320),
        h: snap(source.h || 200),
        z: source.z || 1,
        widgets: widgets
    };
}

function idNumber(id, prefix) {
    var n = parseInt(String(id || '').replace(prefix, ''), 10);
    return isNaN(n) ? 0 : n;
}

function clearDashboard() {
    state.blocks = [];
    state.els = {};
    while (canvas.firstChild) canvas.removeChild(canvas.firstChild);
}

/**
 * Применяет конфигурацию дашборда (из dashboard.json или импорта).
 * Возвращает количество блоков.
 */
function applyConfig(config) {
    if (!config || !Array.isArray(config.blocks)) {
        throw new Error('Неверный формат конфигурации');
    }

    // Сначала находим максимальные номера id, чтобы новые блоки не совпали
    // с уже существующими.
    var maxBlock = 0;
    var maxWidget = 0;
    var i, w;

    for (i = 0; i < config.blocks.length; i++) {
        var source = config.blocks[i];
        if (!source) continue;

        var blockNumber = idNumber(source.id, 'block-');
        if (blockNumber > maxBlock) maxBlock = blockNumber;

        var sourceWidgets = source.widgets || [];
        for (w = 0; w < sourceWidgets.length; w++) {
            var widgetNumber = idNumber(sourceWidgets[w].id, 'widget-');
            if (widgetNumber > maxWidget) maxWidget = widgetNumber;
        }
    }

    state.nextBlockId = maxBlock + 1;
    state.nextWidgetId = maxWidget + 1;
    clearDashboard();

    for (i = 0; i < config.blocks.length; i++) {
        var block = normalizeBlock(config.blocks[i]);
        state.blocks.push(block);

        blockNumber = idNumber(block.id, 'block-');
        if (blockNumber > maxBlock) maxBlock = blockNumber;

        for (w = 0; w < block.widgets.length; w++) {
            widgetNumber = idNumber(block.widgets[w].id, 'widget-');
            if (widgetNumber > maxWidget) maxWidget = widgetNumber;
            if (block.widgets[w].addr) state.knownAddrs[block.widgets[w].addr] = true;
            if (block.widgets[w].addr2) state.knownAddrs[block.widgets[w].addr2] = true;
        }

        renderBlock(block);
    }

    state.nextBlockId = maxBlock + 1;
    state.nextWidgetId = maxWidget + 1;

    updateAddrDatalist();
    updateAllWidgets();

    if (config.serverUrl) startPolling(resolveServerUrl(config.serverUrl), config.pollInterval || 1000);

    return state.blocks.length;
}

function buildConfig() {
    var blocks = [];

    for (var i = 0; i < state.blocks.length; i++) {
        var block = state.blocks[i];
        var widgets = [];

        for (var w = 0; w < block.widgets.length; w++) {
            var widget = block.widgets[w];
            widgets.push({
                id: widget.id, type: widget.type, addr: widget.addr, label: widget.label,
                units: widget.units, addr2: widget.addr2, units2: widget.units2,
                sep: widget.sep, precision: widget.precision != null ? widget.precision : 0
            });
        }

        blocks.push({
            id: block.id, title: block.title,
            headerColor: block.headerColor || null,
            bodyColor: block.bodyColor || null,
            x: block.x, y: block.y, w: block.w, h: block.h, z: block.z,
            widgets: widgets
        });
    }

    return {
        version: 1,
        serverUrl: state.serverUrl,
        pollInterval: state.pollInterval,
        blocks: blocks
    };
}

/* ============================================================
   ОТРИСОВКА
   ============================================================ */
function svgUse(iconId) {
    var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'icon');
    var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', '#' + iconId);
    svg.appendChild(use);
    return svg;
}

function iconButton(className, title, iconId, action) {
    var button = document.createElement('button');
    button.className = className;
    button.title = title;
    button.setAttribute('data-action', action);
    button.appendChild(svgUse(iconId));
    return button;
}

function applyBlockColors(element, block) {
    var header = element.querySelector('.block-header');

    if (block.bodyColor) element.style.backgroundColor = block.bodyColor;

    if (block.headerColor) {
        header.style.backgroundColor = block.headerColor;

        // Подбираем цвет текста под фон, чтобы заголовок всегда читался.
        var isLight = getContrastYIQ(block.headerColor) === 'dark';
        var titleColor = isLight ? 'var(--bg)' : 'var(--fg-dim)';
        var buttonColor = isLight ? 'var(--fg)' : 'var(--fg-dim)';

        header.querySelector('.block-title').style.color = titleColor;
        var buttons = header.querySelectorAll('.block-actions button');
        for (var i = 0; i < buttons.length; i++) buttons[i].style.color = buttonColor;
    }
}

/** Полная перерисовка одного блока. */
function renderBlock(block) {
    var old = document.getElementById(block.id);
    if (old && old.parentNode) old.parentNode.removeChild(old);

    for (var i = 0; i < block.widgets.length; i++) delete state.els[block.widgets[i].id];

    var element = document.createElement('div');
    element.className = 'dash-block';
    element.id = block.id;
    element.style.left = block.x + 'px';
    element.style.top = block.y + 'px';
    element.style.width = block.w + 'px';
    element.style.height = block.h + 'px';
    element.style.zIndex = block.z;

    var header = document.createElement('div');
    header.className = 'block-header';
    header.setAttribute('data-drag-handle', '');

    var title = document.createElement('span');
    title.className = 'block-title';
    title.textContent = block.title;
    header.appendChild(title);

    if (state.interactive) {
        var actions = document.createElement('div');
        actions.className = 'block-actions';
        actions.appendChild(iconButton('btn-edit', 'Настройки', 'icon-cog', 'edit'));
        actions.appendChild(iconButton('btn-del', 'Удалить', 'icon-trash', 'delete'));
        header.appendChild(actions);
    }
    element.appendChild(header);

    var body = document.createElement('div');
    body.className = 'widgets-container';
    body.setAttribute('data-widgets-drop', '');
    for (var w = 0; w < block.widgets.length; w++) body.appendChild(renderWidget(block.widgets[w]));

    if (state.interactive) {
        var addButton = document.createElement('button');
        addButton.className = 'add-widget-btn';
        addButton.title = 'Добавить виджет';
        addButton.appendChild(svgUse('icon-plus'));
        body.appendChild(addButton);
    }
    element.appendChild(body);

    if (state.interactive) {
        var handle = document.createElement('div');
        handle.className = 'resize-handle';
        handle.setAttribute('data-resize-handle', '');
        element.appendChild(handle);
    }

    applyBlockColors(element, block);
    canvas.appendChild(element);

    if (state.onBlockRendered) state.onBlockRendered(block, element);
    return element;
}

/** Создаёт DOM виджета и запоминает ссылки на узлы значений. */
function renderWidget(widget) {
    var root = document.createElement('div');
    root.className = 'widget' +
        (widget.type === 'dual' ? ' dual' : '') +
        (widget.type === 'bool' ? ' bool-widget' : '');
    root.id = widget.id;
    root.title = (widget.label || '') + '\n' + (widget.addr || '') +
        (widget.type === 'dual' ? ' | ' + (widget.addr2 || '') : '');

    var label = document.createElement('div');
    label.className = 'widget-label';

    var value = document.createElement('div');
    value.className = 'widget-value';

    var refs = { root: root, label: label, value: value, type: widget.type };

    if (widget.type === 'bool') {
        var dot = document.createElement('span');
        dot.className = 'bool-indicator';

        var boolText = document.createElement('span');
        boolText.className = 'bool-text';

        value.appendChild(dot);
        value.appendChild(boolText);
        refs.dot = dot;
        refs.main = boolText;
    } else {
        var main = document.createTextNode('---');
        value.appendChild(main);
        refs.main = main;

        if (widget.type === 'value' || widget.type === 'dual') {
            var units = document.createElement('span');
            units.className = 'units';
            value.appendChild(units);
            refs.units = units;
        }

        if (widget.type === 'dual') {
            var sep = document.createElement('span');
            sep.className = 'sep';
            sep.textContent = widget.sep || '/';
            value.appendChild(sep);
            refs.sep = sep;

            var main2 = document.createTextNode('---');
            value.appendChild(main2);
            refs.main2 = main2;

            var units2 = document.createElement('span');
            units2.className = 'units';
            value.appendChild(units2);
            refs.units2 = units2;
        }
    }

    root.appendChild(label);
    root.appendChild(value);

    state.els[widget.id] = refs;
    updateWidget(widget);
    return root;
}

function setText(node, text) {
    if (!node) return;

    if (node.nodeType === 3) {
        // текстовый узел
        if (node.nodeValue !== text) node.nodeValue = text;
    } else {
        // элемент: у него nodeValue всегда null, поэтому только textContent
        if (node.textContent !== text) node.textContent = text;
    }
}

function setVisible(node, visible) {
    if (!node) return;
    var display = visible ? '' : 'none';
    if (node.style.display !== display) node.style.display = display;
}

/** Обновляет значения виджета без пересоздания DOM. */
function updateWidget(widget) {
    var refs = state.els[widget.id];
    if (!refs) return;

    var labelText = widget.label || widget.addr || '—';
    if (refs.label.textContent !== labelText) refs.label.textContent = labelText;

    var item = state.index[widget.addr] || null;
    var value = item ? item.v : null;
    var stale = !!(item && item.q === 0);
    if (refs.root.classList.contains('stale') !== stale) {
        if (stale) refs.root.classList.add('stale');
        else refs.root.classList.remove('stale');
    }

    switch (widget.type) {
        case 'bool': {
            var on = (value === true || value === 1);
            if (refs.dot.className !== (on ? 'bool-indicator bool-on' : 'bool-indicator bool-off')) {
                refs.dot.className = on ? 'bool-indicator bool-on' : 'bool-indicator bool-off';
            }
            setText(refs.main, on ? 'ON' : 'OFF');
            break;
        }
        case 'text': {
            setText(refs.main, value != null ? String(value) : '---');
            break;
        }
        case 'dual': {
            var item2 = state.index[widget.addr2] || null;
            setText(refs.main, item ? formatNum(value, widget.precision) : '---');
            setText(refs.main2, item2 ? formatNum(item2.v, widget.precision) : '---');

            var sepText = widget.sep || '/';
            if (refs.sep.textContent !== sepText) refs.sep.textContent = sepText;

            setVisible(refs.units, !!widget.units);
            setVisible(refs.units2, !!widget.units2);
            if (widget.units && refs.units.textContent !== widget.units) refs.units.textContent = widget.units;
            if (widget.units2 && refs.units2.textContent !== widget.units2) refs.units2.textContent = widget.units2;
            break;
        }
        default: {
            setText(refs.main, item ? formatNum(value, widget.precision) : '---');
            setVisible(refs.units, !!widget.units);
            if (widget.units && refs.units.textContent !== widget.units) refs.units.textContent = widget.units;
            break;
        }
    }
}

function updateAllWidgets() {
    for (var i = 0; i < state.blocks.length; i++) {
        var block = state.blocks[i];
        for (var w = 0; w < block.widgets.length; w++) updateWidget(block.widgets[w]);
    }
}

/* ============================================================
   ДАННЫЕ С СЕРВЕРА
   ============================================================ */
function applyData(data) {
    if (!Array.isArray(data)) return;

    state.opcData = data;

    var index = {};
    var foundNew = false;

    for (var i = 0; i < data.length; i++) {
        var item = data[i];
        if (!item || !item.addr) continue;

        index[item.addr] = item;
        if (!state.knownAddrs[item.addr]) {
            state.knownAddrs[item.addr] = true;
            foundNew = true;
        }
    }

    state.index = index;
    if (foundNew) updateAddrDatalist();

    updateAllWidgets();
}

function updateAddrDatalist() {
    var list = document.getElementById('addr-datalist');
    if (!list) return;

    while (list.firstChild) list.removeChild(list.firstChild);

    var addresses = [];
    for (var addr in state.knownAddrs) {
        if (state.knownAddrs.hasOwnProperty(addr)) addresses.push(addr);
    }
    addresses.sort();

    for (var i = 0; i < addresses.length; i++) {
        var option = document.createElement('option');
        option.value = addresses[i];

        var item = state.index[addresses[i]];
        var id = item && item.id != null ? item.id : '?';
        option.textContent = '[' + id + '] ' + addresses[i];
        list.appendChild(option);
    }
}

/* ============================================================
   ОПРОС СЕРВЕРА
   Цепочка setTimeout вместо setInterval: запросы не накладываются
   друг на друга, даже если сервер отвечает медленно.
   ============================================================ */
function startPolling(url, interval) {
    stopPolling();
    if (!url) return;

    state.serverUrl = url;
    state.pollInterval = Math.max(200, parseInt(interval, 10) || 1000);
    state.pollingEnabled = true;
    state.lastPollOk = false;
    state.lastPollError = '';
    renderStatus();
    fetchHealth();
    schedulePoll(0);
}

function stopPolling() {
    if (state.pollTimer) {
        clearTimeout(state.pollTimer);
        state.pollTimer = null;
    }
    state.serverUrl = '';
    state.pollInterval = 1000;
    state.pollingEnabled = false;
    state.lastPollOk = false;
    state.lastPollError = '';
    renderStatus();
}

function schedulePoll(delay) {
    if (state.pollTimer) clearTimeout(state.pollTimer);

    state.pollTimer = setTimeout(function () {
        state.pollTimer = null;
        pollOnce();
    }, Math.max(0, delay));
}

function pollOnce() {
    var url = state.serverUrl;
    if (!url) return;

    var started = new Date().getTime();

    fetch(url, { cache: 'no-store' })
        .then(function (response) {
            if (!response.ok) throw new Error('HTTP ' + response.status);
            return response.json();
        })
        .then(function (data) {
            applyData(data);
            state.lastPollOk = true;
            state.lastPollError = '';
            renderStatus();
        })
        .catch(function (error) {
            state.lastPollOk = false;
            state.lastPollError = error.message;
            renderStatus();
        })
        .then(function () {
            if (state.serverUrl !== url) return; // за время запроса источник сменили/отключили
            var elapsed = new Date().getTime() - started;
            schedulePoll(state.pollInterval - elapsed);
        });
}

/* ============================================================
   СТАТУС И ИМЯ
   Оператору показываем не адрес API, а состояние: работает /
   нет связи / OPC недоступен. Адрес и текст ошибки — в подсказке.
   ============================================================ */
function renderStatus() {
    var dot = document.getElementById('poll-dot');
    var label = document.getElementById('poll-label');
    var box = document.getElementById('poll-status');
    var button = document.getElementById('url-btn');

    var kind = '';
    var text = 'не подключено';

    if (state.pollingEnabled) {
        if (!state.lastPollOk) {
            kind = 'error';
            text = 'нет связи';
        } else if (state.health && state.health.opc === 'disconnected') {
            kind = 'warn';
            text = 'OPC: нет связи';
        } else {
            kind = 'connected';
            text = 'работает';
        }
    }

    if (dot) dot.className = 'poll-dot' + (kind ? ' ' + kind : '');
    if (label) label.textContent = text;
    if (button) button.classList.toggle('active', kind === 'connected');

    var details = [];
    if (state.serverUrl) details.push('Источник: ' + shortUrl(state.serverUrl));
    if (state.health) {
        details.push('OPC: ' + (state.health.opc || '?'));
        if (typeof state.health.ageMs === 'number' && state.health.ageMs >= 0) {
            details.push('данные: ' + Math.round(state.health.ageMs / 1000) + ' с назад');
        }
        if (state.health.lastError) details.push('Ошибка: ' + state.health.lastError);
    }
    if (state.lastPollError) details.push('Ошибка связи: ' + state.lastPollError);
    if (box) box.title = details.join('\n');

    updateFavicon(kind);
}

/** Имя приложения берём из конфига через /api/health. */
function applyAppName(name) {
    if (!name || name === state.appName) return;
    state.appName = name;

    document.title = state.interactive ? name + ' — редактор' : name;

    var titles = document.querySelectorAll('.toolbar-logo-text');
    for (var i = 0; i < titles.length; i++) titles[i].textContent = name;
}

function fetchHealth() {
    fetch(apiBase() + '/health', { cache: 'no-store' })
        .then(function (response) {
            if (!response.ok) throw new Error('HTTP ' + response.status);
            return response.json();
        })
        .then(function (info) {
            state.health = info;
            applyAppName(info.appName);
            renderStatus();
        })
        .catch(function () {
            state.health = null;
            renderStatus();
        });
}

function startHealthLoop() {
    function tick() {
        fetchHealth();
        setTimeout(tick, 15000);
    }
    tick();
}

/* ============================================================
   ФАВИКОН СО СТАТУСОМ
   Та же марка, что и favicon.svg, плюс цветная точка состояния:
   зелёная — работает, жёлтая — нет OPC, красная — нет связи.
   ============================================================ */
var faviconCache = {};

function updateFavicon(kind) {
    var link = document.getElementById('favicon');
    if (!link) return;

    var color = kind === 'connected' ? '#3fb950'
              : kind === 'warn' ? '#d29922'
              : kind === 'error' ? '#f85149'
              : '';

    var href = faviconCache[color];
    if (!href) {
        var svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32">' +
            '<rect width="32" height="32" rx="7" fill="#0d1117"/>' +
            '<rect x="0.75" y="0.75" width="30.5" height="30.5" rx="6.5" fill="none" stroke="#30363d" stroke-width="1.5"/>' +
            '<path d="M6 19h5l3-8 4 12 3-6h5" fill="none" stroke="#2f81f7" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"/>' +
            (color ? '<circle cx="25.5" cy="25.5" r="5" fill="' + color + '" stroke="#0d1117" stroke-width="2"/>' : '') +
            '</svg>';

        href = 'data:image/svg+xml,' + encodeURIComponent(svg);
        faviconCache[color] = href;
    }

    link.href = href;
}

/* ============================================================
   ЦВЕТ
   ============================================================ */
function getContrastYIQ(hexcolor) {
    hexcolor = String(hexcolor || '').replace('#', '');
    var r = parseInt(hexcolor.substr(0, 2), 16) || 0;
    var g = parseInt(hexcolor.substr(2, 2), 16) || 0;
    var b = parseInt(hexcolor.substr(4, 2), 16) || 0;
    var yiq = ((r * 299) + (g * 587) + (b * 114)) / 1000;
    return (yiq >= 128) ? 'dark' : 'light';
}

startHealthLoop();
