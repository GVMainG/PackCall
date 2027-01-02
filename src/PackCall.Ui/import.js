/* Разбор файлов импорта контактов и разделение на пакеты: чистые функции без обращений к API.
   Номера записей считаются от первой записи исходного файла и не нормализуются. */
window.PackCallImport = (function () {
  'use strict';

  const MAX_PACKET = 10000;

  function parseJson(text) {
    let data;
    try { data = JSON.parse(text); } catch (e) { throw new Error('Файл JSON не разобран: ' + e.message); }
    if (!Array.isArray(data)) throw new Error('Файл JSON должен содержать массив записей контактов.');
    for (let i = 0; i < data.length; i++) {
      const item = data[i];
      if (item !== null && (typeof item !== 'object' || Array.isArray(item)))
        throw new Error('Запись ' + (i + 1) + ' в JSON не является объектом контакта.');
    }
    return data;
  }

  /* Строки CSV по RFC 4180: кавычки, удвоенные кавычки, запятые и переносы внутри кавычек. */
  function csvRows(text) {
    if (text.charCodeAt(0) === 0xFEFF) text = text.slice(1);
    const rows = [];
    let row = [], field = '', inQuotes = false, recordStarted = false, i = 0;
    while (i < text.length) {
      const ch = text[i];
      recordStarted = true;
      if (inQuotes) {
        if (ch === '"') {
          if (text[i + 1] === '"') { field += '"'; i += 2; continue; }
          inQuotes = false; i++; continue;
        }
        field += ch; i++; continue;
      }
      if (ch === '"' && field === '') { inQuotes = true; i++; continue; }
      if (ch === ',') { row.push(field); field = ''; i++; continue; }
      if (ch === '\r' || ch === '\n') {
        row.push(field); field = ''; rows.push(row); row = [];
        recordStarted = false;
        i += ch === '\r' && text[i + 1] === '\n' ? 2 : 1;
        continue;
      }
      field += ch; i++;
    }
    if (inQuotes) throw new Error('В файле CSV не закрыта кавычка.');
    if (recordStarted) { row.push(field); rows.push(row); }
    return rows;
  }

  function parseCsv(text) {
    const rows = csvRows(text);
    if (rows.length === 0) throw new Error('Файл CSV пуст.');
    const header = rows[0].map(function (h) { return h.trim().toLowerCase(); });
    const nameIndex = header.indexOf('displayname');
    const emailIndex = header.indexOf('email');
    const telegramIndex = header.indexOf('telegram');
    if (emailIndex < 0 && telegramIndex < 0)
      throw new Error('В заголовке CSV нужны колонки email и/или telegram.');
    const records = [];
    for (let r = 1; r < rows.length; r++) {
      const cells = rows[r];
      const channels = [];
      const email = emailIndex >= 0 ? (cells[emailIndex] || '') : '';
      const telegram = telegramIndex >= 0 ? (cells[telegramIndex] || '') : '';
      if (email !== '') channels.push({ channel: 'email', address: email });
      if (telegram !== '') channels.push({ channel: 'telegram', address: telegram });
      const record = { channels: channels };
      const displayName = nameIndex >= 0 ? (cells[nameIndex] || '') : '';
      if (displayName !== '') record.displayName = displayName;
      records.push(record);
    }
    return records;
  }

  function packets(records) {
    const result = [];
    for (let start = 0; start < records.length; start += MAX_PACKET)
      result.push({ firstRecordNumber: start + 1, contacts: records.slice(start, start + MAX_PACKET) });
    return result;
  }

  return { MAX_PACKET: MAX_PACKET, parseJson: parseJson, parseCsv: parseCsv, packets: packets };
})();
