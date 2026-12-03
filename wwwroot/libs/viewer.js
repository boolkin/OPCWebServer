/* ============================================================
   Просмотр дашборда: без редактирования.
   Вся отрисовка и опрос — в common.js.
   ============================================================ */

state.interactive = false;

function openEditor(event) {
    event.preventDefault();

    // Токен уже получен в этой сессии — заходим без повторного вопроса.
    if (authToken()) {
        window.location.href = 'editor.html';
        return;
    }

    var password = prompt('Пароль редактора:');
    if (password === null) return;

    fetch(apiBase() + '/auth', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json; charset=utf-8' },
        body: JSON.stringify({ password: password })
    })
        .then(function (response) {
            if (response.status === 429) throw new Error('Слишком много попыток, подождите несколько минут');
            if (response.status === 401) throw new Error('Неверный пароль');
            if (!response.ok) throw new Error('HTTP ' + response.status);
            return response.json();
        })
        .then(function (data) {
            setAuthToken(data.token || '');
            window.location.href = 'editor.html';
        })
        .catch(function (error) {
            // Сервер недоступен — пусть откроет редактор, сохранить он всё равно не сможет.
            if (error.message === 'Неверный пароль' || error.message.indexOf('попыток') >= 0) {
                toast(error.message, 'error');
                return;
            }
            toast('Проверка пароля недоступна: ' + error.message, 'error');
            window.location.href = 'editor.html';
        });
}

fetch('dashboard.json', { cache: 'no-store' })
    .then(function (response) {
        if (!response.ok) throw new Error('не найден');
        return response.json();
    })
    .then(function (config) {
        var count = applyConfig(config);
        toast('Загружено блоков: ' + count, 'success');
    })
    .catch(function (error) {
        toast('dashboard.json не загружен: ' + error.message, 'error');
    });
