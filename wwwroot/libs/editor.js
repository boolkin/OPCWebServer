/* ============================================================
   Редактор дашборда.
   Отрисовка, конфиг и опрос — в common.js; здесь только
   интерактивность: модалки, drag&drop, ресайз, импорт/деплой.
   ============================================================ */

state.interactive = true;
state.onBlockRendered = decorateBlock;

var modal = { blockId: null, widgetBlockId: null, widgetId: null };
var blockDrag = null;
var blockResize = null;
var widgetDragData = null;

/* ============================================================
   МОДАЛКИ
   ============================================================ */
function openModal(id) {
    var element = document.getElementById(id);
    if (element) element.classList.add('active');
}

function closeModal(id) {
    var element = document.getElementById(id);
    if (element) element.classList.remove('active');

    modal.blockId = null;
    modal.widgetBlockId = null;
    modal.widgetId = null;
}

document.querySelectorAll('.modal-overlay').forEach(function (overlay) {
    overlay.addEventListener('mousedown', function (event) {
        if (event.target === overlay) closeModal(overlay.id);
    });
});

// Пользователь выбрал свой цвет — включаем его (флаг active читает saveBlockModal).
['bm-header-color', 'bm-body-color'].forEach(function (id) {
    var input = document.getElementById(id);
    if (!input) return;
    input.addEventListener('input', function () {
        this.dataset.active = 'true';
        this.style.opacity = '1';
    });
});

document.addEventListener('keydown', function (event) {
    if (event.key !== 'Escape') return;
    document.querySelectorAll('.modal-overlay.active').forEach(function (overlay) {
        closeModal(overlay.id);
    });
});

/* ============================================================
   БЛОКИ
   ============================================================ */
function maxZ() {
    var max = 0;
    for (var i = 0; i < state.blocks.length; i++) {
        if (state.blocks[i].z > max) max = state.blocks[i].z;
    }
    return max;
}

function addBlock() {
    var block = normalizeBlock({
        title: 'Новый блок',
        x: 40 + Math.random() * 200,
        y: 40 + Math.random() * 200,
        w: 320,
        h: 200,
        widgets: []
    });
    block.z = maxZ() + 1;

    state.blocks.push(block);
    renderBlock(block);
}

function removeBlock(blockId) {
    var kept = [];

    for (var i = 0; i < state.blocks.length; i++) {
        var block = state.blocks[i];
        if (block.id !== blockId) { kept.push(block); continue; }

        // Убираем ссылки на DOM удалённых виджетов, иначе они обновляются впустую.
        for (var w = 0; w < block.widgets.length; w++) delete state.els[block.widgets[w].id];
    }
    state.blocks = kept;

    var element = document.getElementById(blockId);
    if (element && element.parentNode) element.parentNode.removeChild(element);
}

function closestAction(node) {
    while (node && node !== document) {
        if (node.getAttribute && node.getAttribute('data-action')) return node;
        node = node.parentNode;
    }
    return null;
}

function decorateBlock(block, element) {
    var header = element.querySelector('[data-drag-handle]');
    var container = element.querySelector('[data-widgets-drop]');
    var resize = element.querySelector('[data-resize-handle]');

    var editButton = element.querySelector('[data-action="edit"]');
    if (editButton) {
        editButton.addEventListener('click', function (event) {
            event.stopPropagation();
            openBlockModal(block.id);
        });
    }

    var deleteButton = element.querySelector('[data-action="delete"]');
    if (deleteButton) {
        deleteButton.addEventListener('click', function (event) {
            event.stopPropagation();
            removeBlock(block.id);
            toast('Блок удалён', 'info');
        });
    }

    header.addEventListener('dblclick', function (event) {
        if (closestAction(event.target)) return;
        openBlockModal(block.id);
    });

    header.addEventListener('mousedown', function (event) {
        if (event.button !== 0 || closestAction(event.target)) return;

        block.z = maxZ() + 1;
        element.style.zIndex = block.z;
        blockDrag = {
            blockId: block.id,
            startX: event.clientX,
            startY: event.clientY,
            origX: block.x,
            origY: block.y
        };
        element.classList.add('dragging-block');
        event.preventDefault();
    });

    if (resize) {
        resize.addEventListener('mousedown', function (event) {
            if (event.button !== 0) return;
            blockResize = {
                blockId: block.id,
                startX: event.clientX,
                startY: event.clientY,
                origW: block.w,
                origH: block.h
            };
            event.preventDefault();
            event.stopPropagation();
        });
    }

    var addButton = element.querySelector('.add-widget-btn');
    if (addButton) {
        addButton.addEventListener('click', function (event) {
            event.stopPropagation();
            openWidgetModal(block.id, null);
        });
    }

    var widgets = element.querySelectorAll('.widget');
    for (var i = 0; i < widgets.length; i++) {
        bindWidget(block, widgets[i]);
    }

    container.addEventListener('dragover', function (event) { onDragOver(event, container); });
    container.addEventListener('dragleave', function (event) {
        if (!container.contains(event.relatedTarget)) clearInsertMarks(container);
    });
    container.addEventListener('drop', function (event) { onDrop(event, block, container); });
}

function bindWidget(block, element) {
    var widgetId = element.id;
    element.draggable = true;

    element.addEventListener('click', function (event) {
        event.stopPropagation();
        openWidgetModal(block.id, widgetId);
    });

    element.addEventListener('dragstart', function (event) {
        widgetDragData = { srcBlockId: block.id, widgetId: widgetId };
        element.classList.add('widget-dragging');
        event.dataTransfer.effectAllowed = 'move';
        event.dataTransfer.setData('text/plain', widgetId);
    });

    element.addEventListener('dragend', function () {
        element.classList.remove('widget-dragging');
        clearInsertMarks(document);
        setTimeout(function () { widgetDragData = null; }, 50);
    });
}

/* ============================================================
   DRAG & DROP ВИДЖЕТОВ
   ============================================================ */
function clearInsertMarks(scope) {
    var marked = scope.querySelectorAll ? scope.querySelectorAll('.insert-before, .insert-after') : [];
    for (var i = 0; i < marked.length; i++) {
        marked[i].classList.remove('insert-before');
        marked[i].classList.remove('insert-after');
    }
}

function getInsertIndex(container, clientX) {
    var widgets = container.querySelectorAll('.widget:not(.widget-dragging)');
    if (widgets.length === 0) return 0;

    for (var i = 0; i < widgets.length; i++) {
        var rect = widgets[i].getBoundingClientRect();
        if (clientX < rect.left + rect.width / 2) return i;
    }
    return widgets.length;
}

function onDragOver(event, container) {
    event.preventDefault();
    event.dataTransfer.dropEffect = 'move';

    clearInsertMarks(container);

    var index = getInsertIndex(container, event.clientX);
    var widgets = container.querySelectorAll('.widget');
    if (index < widgets.length) widgets[index].classList.add('insert-before');
    else if (widgets.length > 0) widgets[widgets.length - 1].classList.add('insert-after');
}

function onDrop(event, block, container) {
    event.preventDefault();
    clearInsertMarks(container);

    if (!widgetDragData) return;

    var source = findBlock(widgetDragData.srcBlockId);
    if (!source) return;

    var sourceIndex = -1;
    for (var i = 0; i < source.widgets.length; i++) {
        if (source.widgets[i].id === widgetDragData.widgetId) { sourceIndex = i; break; }
    }
    if (sourceIndex === -1) return;

    var widget = source.widgets.splice(sourceIndex, 1)[0];
    var target = findBlock(block.id);
    if (!target) {
        source.widgets.splice(sourceIndex, 0, widget);
        return;
    }

    var insertAt = getInsertIndex(container, event.clientX);
    if (widgetDragData.srcBlockId === block.id && sourceIndex < insertAt) insertAt--;

    if (insertAt < 0) insertAt = 0;
    if (insertAt > target.widgets.length) insertAt = target.widgets.length;
    target.widgets.splice(insertAt, 0, widget);

    if (widgetDragData.srcBlockId !== block.id) renderBlock(source);
    renderBlock(target);

    widgetDragData = null;
}

/* ============================================================
   МЫШЬ: перемещение и ресайз блока
   ============================================================ */
document.addEventListener('mousemove', function (event) {
    if (blockDrag) {
        var block = findBlock(blockDrag.blockId);
        if (!block) return;

        block.x = snap(Math.max(0, blockDrag.origX + event.clientX - blockDrag.startX));
        block.y = snap(Math.max(0, blockDrag.origY + event.clientY - blockDrag.startY));

        var element = document.getElementById(block.id);
        if (element) {
            element.style.left = block.x + 'px';
            element.style.top = block.y + 'px';
        }
    }

    if (blockResize) {
        var resized = findBlock(blockResize.blockId);
        if (!resized) return;

        resized.w = snap(Math.max(140, blockResize.origW + event.clientX - blockResize.startX));
        resized.h = snap(Math.max(80, blockResize.origH + event.clientY - blockResize.startY));

        var box = document.getElementById(resized.id);
        if (box) {
            box.style.width = resized.w + 'px';
            box.style.height = resized.h + 'px';
        }
    }
});

document.addEventListener('mouseup', function () {
    if (blockDrag) {
        var element = document.getElementById(blockDrag.blockId);
        if (element) element.classList.remove('dragging-block');
        blockDrag = null;
    }
    blockResize = null;
});

/* ============================================================
   МОДАЛКА БЛОКА
   ============================================================ */
function cssColor(name, fallback) {
    var value = getComputedStyle(document.documentElement).getPropertyValue(name);
    value = (value || '').trim();
    return value.charAt(0) === '#' ? value : fallback;
}

function setColorInput(input, color, cssName) {
    if (!input) return;
    input.value = color || cssColor(cssName || '--card', '#161b22');
    input.dataset.active = color ? 'true' : 'false';
    input.style.opacity = color ? '1' : '0.5';
}

function resetBlockColor(type) {
    var input = document.getElementById('bm-' + type + '-color');
    if (!input) return;
    input.dataset.active = 'false';
    input.style.opacity = '0.5';
}

function openBlockModal(blockId) {
    var block = findBlock(blockId);
    if (!block) return;

    modal.blockId = blockId;

    document.getElementById('bm-title').value = block.title;
    setColorInput(document.getElementById('bm-header-color'), block.headerColor, '--panel');
    setColorInput(document.getElementById('bm-body-color'), block.bodyColor, '--card');

    openModal('block-modal');
    setTimeout(function () { document.getElementById('bm-title').focus(); }, 100);
}

function saveBlockModal() {
    var block = findBlock(modal.blockId);
    if (!block) return;

    var titleInput = document.getElementById('bm-title');
    var headerInput = document.getElementById('bm-header-color');
    var bodyInput = document.getElementById('bm-body-color');

    block.title = titleInput.value.trim() || 'Без названия';
    block.headerColor = headerInput.dataset.active === 'true' ? headerInput.value : null;
    block.bodyColor = bodyInput.dataset.active === 'true' ? bodyInput.value : null;

    renderBlock(block);
    closeModal('block-modal');
}

function deleteBlockFromModal() {
    removeBlock(modal.blockId);
    toast('Блок удалён', 'info');
    closeModal('block-modal');
}

function copyBlockFromModal() {
    var block = findBlock(modal.blockId);
    if (!block) return;

    var copy = normalizeBlock(JSON.parse(JSON.stringify(block)));
    copy.id = genBlockId();
    copy.title = block.title + ' (копия)';
    copy.x = snap(block.x + 30);
    copy.y = snap(block.y + 30);
    copy.z = maxZ() + 1;
    copy.widgets = block.widgets.map(function (widget) {
        var cloned = normalizeWidget(JSON.parse(JSON.stringify(widget)));
        cloned.id = genWidgetId();
        return cloned;
    });

    state.blocks.push(copy);
    renderBlock(copy);

    toast('Блок скопирован', 'info');
    closeModal('block-modal');
}

/* ============================================================
   МОДАЛКА ВИДЖЕТА
   ============================================================ */
function onWidgetTypeChange() {
    var type = document.getElementById('wm-type').value;
    var isDual = type === 'dual';
    var isNumeric = (type === 'value' || type === 'dual');

    document.getElementById('wm-addr2-field').style.display = isDual ? '' : 'none';
    document.getElementById('wm-units2-field').style.display = isDual ? '' : 'none';
    document.getElementById('wm-sep-field').style.display = isDual ? '' : 'none';
    document.getElementById('wm-units-field').style.display = isNumeric ? '' : 'none';
    document.getElementById('wm-precision-field').style.display = isNumeric ? '' : 'none';
}

function openWidgetModal(blockId, widgetId) {
    var block = findBlock(blockId);
    if (!block) return;

    modal.widgetBlockId = blockId;

    var widget = widgetId ? findWidget(block, widgetId) : null;
    modal.widgetId = widget ? widget.id : null;

    document.getElementById('wm-type').value = widget ? widget.type : 'value';
    document.getElementById('wm-label').value = widget ? widget.label : '';
    document.getElementById('wm-addr').value = widget ? widget.addr : '';
    document.getElementById('wm-addr2').value = widget ? widget.addr2 : '';
    document.getElementById('wm-units').value = widget ? widget.units : '';
    document.getElementById('wm-units2').value = widget ? widget.units2 : '';
    document.getElementById('wm-sep').value = widget ? widget.sep : '/';
    document.getElementById('wm-precision').value = widget && widget.precision != null ? widget.precision : 0;

    onWidgetTypeChange();
    openModal('widget-modal');
    setTimeout(function () { document.getElementById('wm-label').focus(); }, 100);
}

function saveWidgetModal() {
    var block = findBlock(modal.widgetBlockId);
    if (!block) return;

    var config = normalizeWidget({
        id: modal.widgetId || genWidgetId(),
        type: document.getElementById('wm-type').value,
        addr: document.getElementById('wm-addr').value.trim(),
        label: document.getElementById('wm-label').value.trim(),
        units: document.getElementById('wm-units').value.trim(),
        addr2: document.getElementById('wm-addr2').value.trim(),
        units2: document.getElementById('wm-units2').value.trim(),
        sep: document.getElementById('wm-sep').value.trim(),
        precision: parseInt(document.getElementById('wm-precision').value, 10) || 0
    });

    if (modal.widgetId) {
        for (var i = 0; i < block.widgets.length; i++) {
            if (block.widgets[i].id === modal.widgetId) { block.widgets[i] = config; break; }
        }
    } else {
        block.widgets.push(config);
    }

    if (config.addr) state.knownAddrs[config.addr] = true;
    if (config.addr2) state.knownAddrs[config.addr2] = true;
    updateAddrDatalist();

    renderBlock(block);
    closeModal('widget-modal');
}

function deleteWidgetFromModal() {
    var block = findBlock(modal.widgetBlockId);
    if (!block || !modal.widgetId) return;

    var kept = [];
    for (var i = 0; i < block.widgets.length; i++) {
        if (block.widgets[i].id !== modal.widgetId) kept.push(block.widgets[i]);
    }
    block.widgets = kept;

    renderBlock(block);
    toast('Виджет удалён', 'info');
    closeModal('widget-modal');
}

function copyWidgetFromModal() {
    var block = findBlock(modal.widgetBlockId);
    if (!block || !modal.widgetId) return;

    for (var i = 0; i < block.widgets.length; i++) {
        if (block.widgets[i].id !== modal.widgetId) continue;

        var copy = normalizeWidget(JSON.parse(JSON.stringify(block.widgets[i])));
        copy.id = genWidgetId();
        block.widgets.splice(i + 1, 0, copy);

        renderBlock(block);
        toast('Виджет скопирован', 'info');
        closeModal('widget-modal');
        return;
    }
}

/* ============================================================
   ИСТОЧНИК ДАННЫХ
   ============================================================ */
function openUrlModal() {
    document.getElementById('um-url').value = state.serverUrl;
    document.getElementById('um-interval').value = state.pollInterval;
    openModal('url-modal');
    setTimeout(function () { document.getElementById('um-url').focus(); }, 100);
}

function startUrlPolling() {
    var url = document.getElementById('um-url').value.trim();
    var interval = parseInt(document.getElementById('um-interval').value, 10) || 1000;

    if (!url) {
        toast('Укажите URL', 'error');
        return;
    }

    startPolling(resolveServerUrl(url), interval);
    closeModal('url-modal');
    toast('Опрос запущен: ' + url, 'success');
}

function stopUrlPolling() {
    stopPolling();
}

function openDataModal() {
    var content = document.getElementById('data-modal-content');
    content.textContent = state.opcData.length === 0
        ? 'Нет данных'
        : JSON.stringify(state.opcData, null, 2);
    openModal('data-modal');
}

/* ============================================================
   ЭКСПОРТ / ИМПОРТ / ДЕПЛОЙ
   ============================================================ */
function exportDashboard() {
    var blob = new Blob([JSON.stringify(buildConfig(), null, 2)], { type: 'application/json' });
    var url = URL.createObjectURL(blob);

    var link = document.createElement('a');
    link.href = url;
    link.download = 'dashboard.json';
    link.click();

    URL.revokeObjectURL(url);
    toast('Конфиг экспортирован', 'success');
}

function deployDashboard() {
    if (!state.serverUrl) {
        toast('Сначала подключитесь к источнику данных', 'error');
        return;
    }
    postDashboard(JSON.stringify(buildConfig(), null, 2));
}

function postDashboard(body) {
    var headers = { 'Content-Type': 'application/json; charset=utf-8' };
    var token = authToken();
    if (token) headers['X-Auth-Token'] = token;

    fetch(apiBase() + '/save', { method: 'POST', headers: headers, body: body })
        .then(function (response) {
            if (response.status === 401) {
                // Токена нет или он устарел — просим пароль и повторяем.
                setAuthToken('');
                askPasswordAndSave(body);
                return null;
            }
            if (!response.ok) throw new Error('HTTP ' + response.status);
            return response.text();
        })
        .then(function (text) {
            if (text !== null) toast('Сохранено на сервере', 'success');
        })
        .catch(function (error) {
            toast('Ошибка сохранения: ' + error.message, 'error');
        });
}

function askPasswordAndSave(body) {
    var password = prompt('Пароль редактора:');
    if (password === null) return;

    fetch(apiBase() + '/auth', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json; charset=utf-8' },
        body: JSON.stringify({ password: password })
    })
        .then(function (response) {
            if (response.status === 429) throw new Error('Слишком много попыток, подождите несколько минут');
            if (!response.ok) throw new Error('Неверный пароль');
            return response.json();
        })
        .then(function (data) {
            setAuthToken(data.token || '');
            postDashboard(body);
        })
        .catch(function (error) {
            toast(error.message, 'error');
        });
}

function handleImport(event) {
    var file = event.target.files[0];
    if (!file) return;

    var reader = new FileReader();
    reader.onload = function (e) {
        try {
            var count = applyConfig(JSON.parse(e.target.result));
            toast('Загружено блоков: ' + count, 'success');
        } catch (error) {
            toast('Ошибка импорта: ' + error.message, 'error');
        }
    };
    reader.readAsText(file);

    event.target.value = '';
}

/* ============================================================
   СТАРТ
   ============================================================ */
fetch('dashboard.json', { cache: 'no-store' })
    .then(function (response) {
        if (!response.ok) throw new Error('не найден');
        return response.json();
    })
    .then(function (config) {
        applyConfig(config);
    })
    .catch(function (error) {
        toast('dashboard.json не загружен: ' + error.message, 'error');
    });
