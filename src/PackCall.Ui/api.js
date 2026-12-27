/* Единый клиентский слой HTTP API: обрыв сети отличается от HTTP-ошибки,
   ключи errors нормализуются без учёта регистра, запись не повторяется автоматически. */
window.PackCallApi = (function () {
  'use strict';

  async function request(method, path, body) {
    const init = { method: method, headers: {} };
    if (body !== undefined) {
      init.headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(body);
    }
    let response;
    try {
      response = await fetch(path, init);
    } catch (e) {
      return { ok: false, kind: 'network' };
    }
    let text;
    try {
      text = await response.text();
    } catch (e) {
      return { ok: false, kind: 'network', status: response.status };
    }
    let data = null;
    if (text) {
      try { data = JSON.parse(text); } catch (e) { data = null; }
    }
    if (response.ok) {
      return { ok: true, status: response.status, data: data, location: response.headers.get('Location') };
    }
    return { ok: false, kind: 'http', status: response.status, data: data };
  }

  function fieldErrors(result) {
    const map = {};
    const errors = result && result.data && result.data.errors;
    if (errors && typeof errors === 'object') {
      for (const key of Object.keys(errors)) {
        map[key.toLowerCase()] = [].concat(errors[key]).map(String);
      }
    }
    return map;
  }

  function problemText(result) {
    if (!result) return 'Неизвестная ошибка.';
    if (result.kind === 'network') return 'Связь с сервером потеряна.';
    const d = result.data;
    if (d && typeof d === 'object') {
      const parts = [];
      if (d.title) parts.push(String(d.title));
      if (d.detail) parts.push(String(d.detail));
      if (parts.length) return parts.join(' ');
      const errors = fieldErrors(result);
      const flat = Object.keys(errors).map(function (k) { return errors[k].join(' '); }).filter(Boolean);
      if (flat.length) return flat.join(' ');
    }
    return 'Сервер вернул ошибку ' + (result.status || '') + '.';
  }

  function readErrorText(result) {
    if (result.kind === 'network') {
      return 'Не удалось связаться с сервером. Прежние данные сохранены; проверьте соединение и повторите чтение.';
    }
    return problemText(result) + ' Повторите чтение.';
  }

  return {
    request: request,
    get: function (p) { return request('GET', p); },
    post: function (p, b) { return request('POST', p, b === undefined ? {} : b); },
    patch: function (p, b) { return request('PATCH', p, b); },
    del: function (p) { return request('DELETE', p); },
    fieldErrors: fieldErrors,
    problemText: problemText,
    readErrorText: readErrorText
  };
})();
