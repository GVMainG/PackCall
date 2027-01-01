/* Панель PackCall: Vue 3 без сборщика. Предметные операции — только через HTTP API (api.js).
   Код сгруппирован по понятиям: Кампании, Отправки, Контакты, Черновик, Управление. */
(function () {
  'use strict';
  const Api = window.PackCallApi;
  const Import = window.PackCallImport;

  const CAMPAIGN_STATUS = {
    Forming: 'Формируется', Draft: 'Черновик', InProgress: 'Идёт отправка',
    Paused: 'На паузе', Completed: 'Завершена', Failed: 'Ошибка'
  };
  const CAMPAIGN_TAG = { Forming: 'running', Draft: '', InProgress: 'running', Paused: 'pause', Completed: 'done', Failed: 'bad' };
  const CHANNEL_LABEL = { email: 'Email', telegram: 'Telegram · ID чата' };
  const ROUTE_NOTICE = { Idle: 'Готовая работа без новых попыток и результатов не менее пяти минут.',
    Quota: 'Ожидание квоты.', Retry: 'Ожидание назначенного повтора.' };
  const PAGE_SIZES = [1, 5, 10, 20, 50, 100];

  const Pager = {
    props: ['page', 'pageSize', 'totalPages', 'totalCount', 'sizes'],
    emits: ['change'],
    template: `
      <div class="pager" v-if="totalCount > 0">
        <span class="pager-info">Всего: {{ totalCount }}</span>
        <label class="pager-size">На странице
          <select :value="pageSize" @change="$emit('change', { page: 1, size: Number($event.target.value) })">
            <option v-for="s in sizes" :key="s" :value="s">{{ s }}</option>
          </select>
        </label>
        <div class="pager-buttons" v-if="totalPages > 1">
          <button type="button" class="outline" :disabled="page <= 1"
                  @click="$emit('change', { page: page - 1, size: pageSize })">Назад</button>
          <span>Страница {{ page }} из {{ totalPages }}</span>
          <button type="button" class="outline" :disabled="page >= totalPages"
                  @click="$emit('change', { page: page + 1, size: pageSize })">Вперёд</button>
        </div>
      </div>`
  };

  function parseRoute() {
    const parts = location.hash.replace(/^#\/?/, '').split('/').filter(Boolean);
    if (parts[0] === 'contacts') {
      if (parts[1] === 'new') return { view: 'contact-new', id: null };
      if (parts[1] === 'import') return { view: 'contacts-import', id: null };
      if (parts[1]) return { view: 'contact', id: parts[1] };
      return { view: 'contacts', id: null };
    }
    if (parts[0] === 'campaigns') {
      if (parts[1] === 'new') return { view: 'campaign-new', id: null };
      if (parts[1] && parts[2] === 'edit') return { view: 'campaign-edit', id: parts[1] };
      if (parts[1]) return { view: 'campaign', id: parts[1] };
    }
    return { view: 'campaigns', id: null };
  }

  function emptyList() {
    return { items: [], pageNumber: 1, pageSize: 20, totalCount: 0, totalPages: 0, loading: false, loaded: false, error: null };
  }

  const app = Vue.createApp({
    components: { pager: Pager },
    data() {
      return {
        route: parseRoute(),
        pageSizes: PAGE_SIZES,
        environment: null,
        notice: { text: null, kind: 'info', refresh: false },
        dialog: { title: '', lines: [], confirmLabel: '', danger: false, busy: false, action: null },
        campaigns: emptyList(),
        card: { data: null, loading: false, loaded: false, error: null, notFound: false },
        retry: { open: false, failed: true, unknown: false, operators: {}, busy: false, telegramBudgetStars: '' },
        contacts: Object.assign(emptyList(), { search: '', channel: '', subscription: '' }),
        channels: { list: [], loading: false, loaded: false, error: null },
        operatorCatalog: { list: [], loading: false, loaded: false, error: null },
        contactForm: {
          ready: false, loading: false, error: null, notFound: false, busy: false,
          displayName: '', addresses: {}, original: [], errors: {}, generalError: null
        },
        contactImport: {
          fileName: null, records: null, packetList: [], busy: false, parseError: null,
          error: null, interrupted: false, done: false, importedCount: 0, skipped: [], nextPacket: 0
        },
        draft: {
          ready: false, loading: false, error: null, notFound: false, busy: false,
          name: '', messageText: '', original: null, isRetry: false, channels: [], operators: {}, operatorsOpen: false,
          selection: 'manual', picked: {}, errors: {}, generalError: null, conflictText: null, conflictId: null
        },
        picker: Object.assign(emptyList(), { search: '', channel: '', subscription: '' }),
        seq: { campaigns: 0, card: 0, contacts: 0, contact: 0, channels: 0, operators: 0, picker: 0, draft: 0 }
      };
    },
    computed: {
      section() { return ['contacts', 'contact', 'contact-new', 'contacts-import'].includes(this.route.view) ? 'contacts' : 'campaigns'; },
      environmentLabel() { return this.environment ? 'Окружение: ' + this.environment : 'Окружение неизвестно'; },
      cardStatus() { return this.card.data ? this.card.data.campaign.status : null; },
      formation() { return this.card.data ? this.card.data.formation : null; },
      stats() { return this.card.data ? this.card.data.deliveries : null; },
      summary() { return this.card.data && this.card.data.summary; },
      retryBases() { return this.summary?.retryCancellationBases || []; },
      retryFullyCancelled() {
        return this.cardStatus === 'Completed' && this.stats.total > 0 &&
          this.retryBases.reduce((count, basis) => count + basis.deliveryCount, 0) === this.stats.total;
      },
      formingDuration() {
        if (this.cardStatus !== 'Forming' || !this.card.data || !this.card.data.campaign.createdAt) return null;
        const seconds = Math.max(0, Math.floor((Date.now() - new Date(this.card.data.campaign.createdAt).getTime()) / 1000));
        return seconds < 60 ? seconds + ' с' : Math.floor(seconds / 60) + ' мин ' + (seconds % 60) + ' с';
      },
      canDelete() { return ['Forming', 'Draft', 'Completed', 'Failed'].includes(this.cardStatus); },
      canRetry() {
        return ['InProgress', 'Paused', 'Completed'].includes(this.cardStatus) &&
          (this.stats.failed > 0 || this.stats.unknown > 0);
      },
      pickedCount() { return Object.keys(this.draft.picked).length; },
      contactChannelKeys() {
        const keys = this.channels.list.slice();
        for (const key of Object.keys(this.contactForm.addresses)) if (!keys.includes(key)) keys.push(key);
        return keys;
      },
      contactChannelsErrors() {
        const parts = [];
        for (const key of Object.keys(this.contactForm.errors)) {
          if (key.startsWith('channels')) parts.push(this.contactForm.errors[key].join(' '));
        }
        return parts.join(' ');
      }
    },
    watch: {
      route(next) { this.onRoute(next); },
      // Листбокс оператора: вновь отмеченный канал начинает выбор с «Авто» и не воскрешает
      // прежний явный выбор после снятия канала; сохранённые значения остальных каналов не трогаем.
      'draft.channels'(keys, previous) {
        const before = previous || [];
        for (const key of keys) if (!before.includes(key)) this.draft.operators[key] = '';
      }
    },
    mounted() {
      window.addEventListener('hashchange', () => { this.route = parseRoute(); });
      this.loadEnvironment();
      this.onRoute(this.route);
    },
    methods: {
      /* --- Общее --- */
      async loadEnvironment() {
        const r = await Api.get('/api/environment');
        this.environment = r.ok && r.data && r.data.environment ? r.data.environment : null;
      },
      fmtDate(value) {
        if (value === null || value === undefined || value === '') return '—';
        const date = new Date(value);
        return isNaN(date.getTime()) ? String(value) : date.toLocaleString();
      },
      campaignStatusText(s) { return CAMPAIGN_STATUS[s] || String(s == null ? '—' : s); },
      campaignTagClass(s) { return CAMPAIGN_TAG[s] || ''; },
      channelLabel(key) { return CHANNEL_LABEL[key] || key; },
      formatPercent(value) { return new Intl.NumberFormat('ru', { maximumFractionDigits: 1 }).format(value) + '%'; },
      routeNotice(reason) { return ROUTE_NOTICE[reason]; },
      contactLabel(contact) {
        const addresses = (contact.channels || []).map(c => c.address).filter(Boolean).join(' · ');
        return contact.displayName ? contact.displayName + (addresses ? ' · ' + addresses : '') : (addresses || 'Без имени');
      },
      setNotice(kind, text, refresh) { this.notice = { kind: kind, text: text, refresh: !!refresh }; },
      unknownWriteNotice() {
        this.setNotice('unknown', 'Результат неизвестен: ответ сервера не получен. Автоматического повтора нет. Перечитайте состояние и при необходимости повторите действие вручную.', true);
      },
      refreshAfterUnknown() {
        this.notice = { text: null, kind: 'info', refresh: false };
        this.onRoute(this.route, true);
      },
      onRoute(route, keepNotice) {
        if (this.$refs.dialog && this.$refs.dialog.open) this.$refs.dialog.close();
        this.dialog.busy = false;
        if (!keepNotice && ['campaign-new', 'campaign-edit', 'contact-new', 'contacts-import'].includes(route.view)) {
          this.notice = { text: null, kind: 'info', refresh: false };
        }
        this.$nextTick(() => { if (this.$refs.main) this.$refs.main.focus({ preventScroll: true }); });
        switch (route.view) {
          case 'campaigns': this.loadCampaigns(); break;
          case 'campaign':
            this.card.data = null; this.card.loaded = false; this.card.error = null; this.card.notFound = false;
            this.retry = { open: false, failed: true, unknown: false, operators: {}, busy: false, telegramBudgetStars: '' };
            if (this.draft.conflictId !== route.id) this.draft.conflictText = null;
            this.loadCard(route.id);
            break;
          case 'contacts': this.loadChannels(); this.loadContacts(); break;
          case 'contacts-import': this.resetContactImport(); break;
          case 'contact':
            this.resetContactForm();
            this.loadChannels();
            this.loadContact(route.id);
            break;
          case 'contact-new':
            this.resetContactForm();
            this.contactForm.ready = true;
            this.loadChannels();
            break;
          case 'campaign-new':
            this.resetDraft();
            this.draft.ready = true;
            this.loadChannels();
            this.loadOperators();
            this.loadPicker();
            break;
          case 'campaign-edit':
            this.resetDraft();
            this.loadDraftForEdit(route.id);
            break;
        }
      },

      /* --- Кампании: список и карточка --- */
      async loadCampaigns() {
        const seq = ++this.seq.campaigns;
        this.campaigns.loading = true; this.campaigns.error = null;
        const r = await Api.get('/api/campaigns?pageNumber=' + this.campaigns.pageNumber + '&pageSize=' + this.campaigns.pageSize);
        if (seq !== this.seq.campaigns) return;
        this.campaigns.loading = false;
        if (r.ok) {
          this.applyPage(this.campaigns, r.data);
          // После удаления последней записи страницы возвращаемся на существующую страницу.
          if (this.campaigns.items.length === 0 && this.campaigns.pageNumber > 1) {
            this.campaigns.pageNumber = Math.max(1, this.campaigns.totalPages);
            return this.loadCampaigns();
          }
        } else {
          this.campaigns.error = Api.readErrorText(r);
        }
      },
      applyPage(state, data) {
        state.items = data.items || [];
        state.pageNumber = data.pageNumber;
        state.pageSize = data.pageSize;
        state.totalCount = data.totalCount;
        state.totalPages = data.totalPages;
        state.loaded = true;
      },
      changeCampaignsPage(change) {
        this.campaigns.pageNumber = change.page; this.campaigns.pageSize = change.size;
        this.loadCampaigns();
      },
      async loadCard(id) {
        const seq = ++this.seq.card;
        this.card.loading = true; this.card.error = null;
        const r = await Api.get('/api/campaigns/' + id);
        if (seq !== this.seq.card) return;
        this.card.loading = false;
        if (r.ok) {
          this.card.data = r.data; this.card.loaded = true; this.card.notFound = false;
        } else if (r.kind === 'http' && r.status === 404) {
          this.card.notFound = true; this.card.data = null;
        } else {
          this.card.error = Api.readErrorText(r);
        }
      },
      refreshCard() {
        this.loadCard(this.route.id);
      },

      /* --- Контакты --- */
      contactsQuery(state) {
        let query = '';
        if (state.search.trim()) query += '&search=' + encodeURIComponent(state.search.trim());
        if (state.channel) query += '&channel=' + encodeURIComponent(state.channel);
        if (state.subscription) query += '&subscribed=' + encodeURIComponent(state.subscription);
        return query;
      },
      async loadContacts() {
        const seq = ++this.seq.contacts;
        this.contacts.loading = true; this.contacts.error = null;
        const r = await Api.get('/api/contacts?pageNumber=' + this.contacts.pageNumber + '&pageSize=' + this.contacts.pageSize + this.contactsQuery(this.contacts));
        if (seq !== this.seq.contacts) return;
        this.contacts.loading = false;
        if (r.ok) this.applyPage(this.contacts, r.data);
        else this.contacts.error = Api.readErrorText(r);
      },
      changeContactsPage(change) {
        this.contacts.pageNumber = change.page; this.contacts.pageSize = change.size;
        this.loadContacts();
      },
      searchContacts() { this.contacts.pageNumber = 1; this.loadContacts(); },
      async loadChannels() {
        const seq = ++this.seq.channels;
        this.channels.loading = true; this.channels.error = null;
        const r = await Api.get('/api/channels');
        if (seq !== this.seq.channels) return;
        this.channels.loading = false;
        if (r.ok && Array.isArray(r.data)) { this.channels.list = r.data.map(String); this.channels.loaded = true; }
        else this.channels.error = Api.readErrorText(r);
      },
      async loadOperators() {
        const seq = ++this.seq.operators;
        this.operatorCatalog.loading = true; this.operatorCatalog.error = null;
        const r = await Api.get('/api/operators');
        if (seq !== this.seq.operators) return;
        this.operatorCatalog.loading = false;
        // При ошибке прежний список сохраняется: каталог не подменяется пустым (M5).
        if (r.ok && Array.isArray(r.data)) {
          this.operatorCatalog.list = r.data.map(p => ({ channel: String(p.channel), name: String(p.name), broadcast: p.broadcast }));
          this.operatorCatalog.loaded = true;
        } else this.operatorCatalog.error = Api.readErrorText(r);
      },
      operatorOptions(key) {
        return this.operatorCatalog.list.filter(p => p.channel === key).map(p => p.name);
      },
      operatorLabel(channel, name) {
        const broadcast = this.operatorCatalog.list.find(p => p.channel === channel && p.name === name)?.broadcast;
        if (!broadcast) return name;
        const mode = broadcast.mode === 'paid' ? 'платный' : 'бесплатный';
        return name + ' · ' + mode + ' · до ' + broadcast.messagesPerSecond + ' сообщ./с';
      },
      telegramPaid(name) {
        return this.operatorCatalog.list.some(p => p.channel === 'telegram'
          && (!name || p.name === name) && p.broadcast?.mode === 'paid');
      },
      resetContactForm() {
        this.contactForm = {
          ready: false, loading: false, error: null, notFound: false, busy: false,
          displayName: '', addresses: {}, original: [], errors: {}, generalError: null
        };
      },
      async loadContact(id) {
        const seq = ++this.seq.contact;
        this.contactForm.loading = true; this.contactForm.error = null;
        const r = await Api.get('/api/contacts/' + id);
        if (seq !== this.seq.contact) return;
        this.contactForm.loading = false;
        if (r.ok) {
          const addresses = {};
          for (const pair of r.data.channels || []) addresses[pair.channel] = pair.address;
          this.contactForm.displayName = r.data.displayName || '';
          this.contactForm.addresses = addresses;
          this.contactForm.original = (r.data.channels || []).map(c => ({ channel: c.channel, address: c.address }));
          this.contactForm.ready = true;
        } else if (r.kind === 'http' && r.status === 404) {
          this.contactForm.notFound = true;
        } else {
          this.contactForm.error = Api.readErrorText(r);
        }
      },
      contactFieldError(key) {
        const errors = this.contactForm.errors[key.toLowerCase()];
        return errors ? errors.join(' ') : null;
      },
      async saveContact() {
        if (this.contactForm.busy) return;
        this.contactForm.errors = {}; this.contactForm.generalError = null;
        const channels = [];
        for (const key of this.contactChannelKeys) {
          const value = String(this.contactForm.addresses[key] || '').trim();
          if (value) channels.push({ channel: key, address: value });
        }
        if (channels.length === 0) {
          this.contactForm.generalError = 'Укажите хотя бы один адрес.';
          return;
        }
        if (this.route.view === 'contact') {
          const removed = this.contactForm.original.filter(o =>
            !channels.some(n => n.channel === o.channel && n.address === o.address));
          if (removed.length > 0) {
            this.openDialog('Заменить адреса контакта?',
              ['Убираемые адреса: ' + removed.map(o => o.channel + ' · ' + o.address).join('; '),
               'Созданные отправки сохранят прежние значения адресов.'],
              'Заменить', false, () => this.writeContact('PATCH', '/api/contacts/' + this.route.id, { channels: channels }));
            return;
          }
          return this.writeContact('PATCH', '/api/contacts/' + this.route.id, { channels: channels });
        }
        const body = { channels: channels };
        const name = this.contactForm.displayName.trim();
        if (name) body.displayName = name;
        return this.writeContact('POST', '/api/contacts', body);
      },
      async writeContact(method, path, body) {
        this.contactForm.busy = true;
        const r = await Api.request(method, path, body);
        this.contactForm.busy = false;
        this.closeDialog();
        if (r.ok) {
          const id = r.data && r.data.id ? r.data.id : this.route.id;
          this.setNotice('info', method === 'POST' ? 'Контакт создан. Показан ответ сервера.' : 'Адреса заменены. Показан ответ сервера.');
          if (location.hash === '#/contacts/' + id) {
            // Тот же экран: показываем нормализованный ответ сервера без перезагрузки.
            const addresses = {};
            for (const pair of r.data.channels || []) addresses[pair.channel] = pair.address;
            this.contactForm.displayName = r.data.displayName || '';
            this.contactForm.addresses = addresses;
            this.contactForm.original = (r.data.channels || []).map(c => ({ channel: c.channel, address: c.address }));
            this.contactForm.errors = {}; this.contactForm.generalError = null;
          } else {
            location.hash = '#/contacts/' + id;
          }
          return;
        }
        if (r.kind === 'network') { this.unknownWriteNotice(); return; }
        const errors = Api.fieldErrors(r);
        this.contactForm.errors = errors;
        const known = Object.keys(errors).filter(k => k === 'displayname' || k.startsWith('channels'));
        const rest = Object.keys(errors).filter(k => !known.includes(k)).map(k => errors[k].join(' '));
        let text = rest.length ? rest.join(' ') : (known.length ? '' : Api.problemText(r));
        if (r.status === 409) text = (text ? text + ' ' : '') + 'Адрес уже занят или контакт изменён. Исправьте значения и сохраните снова.';
        if (r.status === 503) text = (text ? text + ' ' : '') + 'Запись откатилась (503). Проверьте состояние контакта и повторите сохранение.';
        this.contactForm.generalError = text || null;
      },

      /* --- Контакты: импорт файла --- */
      resetContactImport() {
        this.contactImport = {
          fileName: null, records: null, packetList: [], busy: false, parseError: null,
          error: null, interrupted: false, done: false, importedCount: 0, skipped: [], nextPacket: 0
        };
      },
      async onImportFile(event) {
        const file = event.target.files && event.target.files[0];
        this.resetContactImport();
        if (!file) return;
        this.contactImport.fileName = file.name;
        try {
          const text = await file.text();
          const records = file.name.toLowerCase().endsWith('.csv') ? Import.parseCsv(text) : Import.parseJson(text);
          if (records.length === 0) throw new Error('Файл не содержит записей.');
          this.contactImport.records = records;
          this.contactImport.packetList = Import.packets(records);
        } catch (e) {
          this.contactImport.parseError = e.message;
        }
        // Повторный выбор того же файла должен снова запускать разбор.
        event.target.value = '';
      },
      async runImport() {
        const state = this.contactImport;
        if (state.busy || !state.packetList.length) return;
        state.busy = true; state.error = null; state.interrupted = false; state.done = false;
        while (state.nextPacket < state.packetList.length) {
          const packet = state.packetList[state.nextPacket];
          const r = await Api.post('/api/contacts/import', packet);
          if (!r.ok) {
            state.busy = false; state.interrupted = true;
            state.error = (r.kind === 'network'
              ? 'Связь с сервером потеряна на пакете ' + (state.nextPacket + 1) + '.'
              : Api.problemText(r)) + ' Импорт не завершён. Подтверждённые контакты сохранены; повтор не создаёт дублей.';
            return;
          }
          state.importedCount += r.data.importedCount;
          for (const skip of r.data.skipped || []) state.skipped.push(skip);
          state.nextPacket++;
        }
        state.busy = false; state.done = true;
        this.loadContacts();
      },
      importAddressText(contact) {
        if (!contact) return '—';
        return (contact.channels || [])
          .map(c => c ? (c.channel || '?') + ' · ' + (c.address == null ? '' : c.address) : '—')
          .join('; ') || '—';
      },

      /* --- Черновик кампании --- */
      resetDraft() {
        this.draft = {
          ready: false, loading: false, error: null, notFound: false, busy: false,
          name: '', messageText: '', original: null, isRetry: false, channels: [], operators: {}, operatorsOpen: false,
          telegramBudgetStars: '',
          selection: 'manual', picked: {}, errors: {}, generalError: null, conflictText: null, conflictId: null
        };
        this.picker = Object.assign(emptyList(), { pageSize: this.picker.pageSize, search: '', channel: '', subscription: '' });
      },
      async loadPicker() {
        const seq = ++this.seq.picker;
        this.picker.loading = true; this.picker.error = null;
        const r = await Api.get('/api/contacts?pageNumber=' + this.picker.pageNumber + '&pageSize=' + this.picker.pageSize + this.contactsQuery(this.picker));
        if (seq !== this.seq.picker) return;
        this.picker.loading = false;
        if (r.ok) this.applyPage(this.picker, r.data);
        else this.picker.error = Api.readErrorText(r);
      },
      changePickerPage(change) {
        this.picker.pageNumber = change.page; this.picker.pageSize = change.size;
        this.loadPicker();
      },
      searchPicker() { this.picker.pageNumber = 1; this.loadPicker(); },
      togglePick(id, checked) {
        if (checked) this.draft.picked[id] = true;
        else delete this.draft.picked[id];
      },
      async loadDraftForEdit(id) {
        const seq = ++this.seq.draft;
        this.draft.loading = true; this.draft.error = null;
        const r = await Api.get('/api/campaigns/' + id);
        if (seq !== this.seq.draft) return;
        this.draft.loading = false;
        if (r.ok) {
          if (r.data.campaign.status !== 'Draft') {
            this.setNotice('error', 'Кампания больше не черновик: редактирование недоступно. Открыта карточка.');
            location.hash = '#/campaigns/' + id;
            return;
          }
          this.draft.name = r.data.campaign.name;
          this.draft.messageText = r.data.campaign.messageText;
          this.draft.isRetry = Boolean(r.data.campaign.parentCampaignId);
          this.draft.original = { name: r.data.campaign.name, messageText: r.data.campaign.messageText };
          this.draft.ready = true;
        } else if (r.kind === 'http' && r.status === 404) {
          this.draft.notFound = true;
        } else {
          this.draft.error = Api.readErrorText(r);
        }
      },
      draftFieldError(key) {
        const errors = this.draft.errors[String(key).toLowerCase()];
        return errors ? errors.join(' ') : null;
      },
      async saveDraft() {
        if (this.draft.busy) return;
        this.draft.errors = {}; this.draft.generalError = null;
        if (this.route.view === 'campaign-edit') {
          const body = {};
          if (this.draft.name !== this.draft.original.name) body.name = this.draft.name;
          if (this.draft.messageText !== this.draft.original.messageText) body.messageText = this.draft.messageText;
          if (Object.keys(body).length === 0) { this.setNotice('info', 'Изменений нет: запрос не отправлялся.'); return; }
          return this.writeDraft('PATCH', '/api/campaigns/' + this.route.id, body);
        }
        if (!this.draft.name.trim() || !this.draft.messageText.trim()) {
          this.draft.generalError = 'Заполните название и текст сообщения.'; return;
        }
        if (this.draft.channels.length === 0) { this.draft.generalError = 'Выберите хотя бы один канал.'; return; }
        if (this.draft.selection === 'manual' && this.pickedCount === 0) {
          this.draft.generalError = 'Отметьте хотя бы один контакт или выберите режим «Все контакты».'; return;
        }
        const body = {
          name: this.draft.name.trim(),
          messageText: this.draft.messageText,
          selection: this.draft.selection === 'all' ? 'all' : 'contactIds',
          channels: this.draft.channels.slice()
        };
        if (this.draft.selection === 'manual') body.contactIds = Object.keys(this.draft.picked);
        const operators = this.draft.channels
          .filter(key => String(this.draft.operators[key] || '').trim())
          .map(key => ({ channel: key, name: String(this.draft.operators[key]).trim() }));
        if (operators.length > 0) body.operators = operators;
        if (this.draft.channels.includes('telegram') && this.telegramPaid(this.draft.operators.telegram)) {
          body.telegramBudgetStars = Number(this.draft.telegramBudgetStars);
        }
        return this.writeDraft('POST', '/api/campaigns', body);
      },
      async writeDraft(method, path, body) {
        this.draft.busy = true;
        const r = await Api.request(method, path, body);
        this.draft.busy = false;
        if (r.ok) {
          const id = method === 'POST' ? (r.data && r.data.id) : this.route.id;
          this.setNotice('info', method === 'POST' ? 'Черновик сохранён без запуска. Проверьте итоги формирования.' : 'Черновик изменён.');
          location.hash = '#/campaigns/' + id;
          return;
        }
        if (r.kind === 'network') { this.unknownWriteNotice(); return; }
        if (method === 'PATCH' && r.status === 409) {
          this.draft.conflictText = 'Название: ' + this.draft.name + '\nТекст: ' + this.draft.messageText;
          this.draft.conflictId = this.route.id;
          this.setNotice('error', 'Конфликт: состояние кампании изменилось (409). Карточка перечитана, несохранённый текст доступен для копирования.');
          location.hash = '#/campaigns/' + this.route.id;
          return;
        }
        this.draft.errors = Api.fieldErrors(r);
        if (this.draft.errors.operators) this.draft.operatorsOpen = true;
        const mapped = ['name', 'messagetext', 'selection', 'channels', 'contactids', 'operators'];
        const rest = Object.keys(this.draft.errors).filter(k => !mapped.includes(k)).map(k => this.draft.errors[k].join(' '));
        this.draft.generalError = rest.length ? rest.join(' ') : (Object.keys(this.draft.errors).length ? null : Api.problemText(r));
        if (r.status === 503) this.draft.generalError = (this.draft.generalError ? this.draft.generalError + ' ' : '') + 'Запись откатилась (503). Проверьте состояние и повторите сохранение.';
      },

      /* --- Управление: подтверждения и команды --- */
      openDialog(title, lines, confirmLabel, danger, action) {
        this.dialog = { title: title, lines: lines, confirmLabel: confirmLabel, danger: danger, busy: false, action: action };
        this.$refs.dialog.showModal();
      },
      closeDialog() {
        if (this.$refs.dialog && this.$refs.dialog.open) this.$refs.dialog.close();
        this.dialog.busy = false;
      },
      confirmDialog() {
        if (this.dialog.busy || !this.dialog.action) return;
        this.dialog.busy = true;
        this.dialog.action();
      },
      commandLines(withRemaining) {
        const c = this.card.data.campaign, f = this.formation, s = this.stats;
        const lines = [
          'Кампания: ' + c.name,
          'Окружение: ' + (this.environment || 'неизвестно'),
          'Сообщение: ' + c.messageText,
          'Каналы: ' + (f.channels.length ? f.channels.join(', ') : 'нет данных'),
          'Контактов: ' + f.selectedContactCount,
          'Планируемый охват: ' + f.plannedReachCount,
          'Отправок всего: ' + s.total
        ];
        if (withRemaining) lines.push('Осталось отправок (в очереди и в работе): ' + (s.waiting + s.inProgress));
        if (s.total === 0) lines.push('Отправок нет: кампания может завершиться сразу после запуска.');
        return lines;
      },
      askStart() { this.openDialog('Запустить кампанию?', this.commandLines(false), 'Отправить', false, () => this.runCommand('start')); },
      askResume() {
        const expiresAt = this.card.data.campaign.expiresAt;
        const expired = expiresAt && Date.parse(expiresAt) <= Date.now();
        const lines = this.commandLines(true);
        if (expired) lines.push('Срок отправки истёк. Подтвердите, что сообщение ещё актуально.');
        this.openDialog('Продолжить отправку?', lines, expired ? 'Подтвердить актуальность' : 'Продолжить',
          false, () => this.runCommand(expired ? 'resume?confirmCurrent=true' : 'resume'));
      },
      askPause() {
        this.openDialog('Приостановить отправку?',
          ['Кампания: ' + this.card.data.campaign.name, 'Начатые отправки могут завершиться после паузы.'],
          'Приостановить', false, () => this.runCommand('pause'));
      },
      askDelete() {
        const lines = ['Кампания: ' + this.card.data.campaign.name, 'Отправки кампании будут удалены вместе с ней.'];
        if (this.cardStatus === 'Forming') lines.push('Формирование ещё не завершено.');
        this.openDialog('Удалить кампанию?', lines, 'Удалить', true, () => this.runDelete());
      },
      askCancel() {
        this.openDialog('Отменить формирование?',
          ['Кампания: ' + this.card.data.campaign.name,
           'Незавершённая кампания будет удалена вместе с доставками.'],
          'Отменить формирование', true, () => this.runCancel());
      },
      async runCancel() {
        const id = this.route.id;
        const r = await Api.post('/api/campaigns/' + id + '/cancel');
        this.dialog.busy = false;
        this.closeDialog();
        if (r.ok) {
          this.setNotice('info', 'Формирование отменено: кампания удалена (204).');
          location.hash = '#/campaigns';
        } else if (r.kind === 'network') {
          this.unknownWriteNotice();
          this.loadCard(id);
        } else if (r.status === 409) {
          this.setNotice('error', 'Кампания больше не формируется. Показано фактическое состояние.');
          this.loadCard(id);
        } else if (r.status === 404) {
          this.setNotice('info', 'Кампания уже удалена.');
          location.hash = '#/campaigns';
        } else {
          this.setNotice('error', Api.problemText(r));
          this.loadCard(id);
        }
      },
      commandErrorText(r) {
        let text = Api.problemText(r);
        const operators = Api.fieldErrors(r).operators;
        if (operators) text += ' ' + operators.join(' ');
        return text;
      },
      async runCommand(kind) {
        const id = this.route.id;
        const r = await Api.post('/api/campaigns/' + id + '/' + kind);
        this.dialog.busy = false;
        this.closeDialog();
        if (r.ok) {
          this.setNotice('info', 'Сервер подтвердил состояние: ' + this.campaignStatusText(r.data && r.data.status) + '.');
        } else if (r.kind === 'network') {
          this.unknownWriteNotice();
        } else {
          this.setNotice('error', this.commandErrorText(r));
        }
        this.loadCard(id);
        // Кнопка-инициатор могла исчезнуть по v-if после смены статуса: фокус — на обновлённый экран.
        this.$nextTick(() => { if (this.$refs.main) this.$refs.main.focus({ preventScroll: true }); });
      },
      async openRetry(event) {
        this.retry.open = event.target.open;
        if (!this.retry.open) return;
        for (const channel of this.formation.channels) this.retry.operators[channel] ??= '';
        if (!this.operatorCatalog.loaded) await this.loadOperators();
      },
      async createRetry() {
        const state = this.retry, id = this.route.id;
        const categories = [];
        if (state.failed) categories.push('Failed');
        if (state.unknown) categories.push('Unknown');
        if (!categories.length || state.busy) return;
        const operators = Object.entries(state.operators)
          .filter(([, name]) => name).map(([channel, name]) => ({ channel, name }));
        state.busy = true;
        const body = { categories, operators };
        if (this.formation.channels.includes('telegram') && this.telegramPaid(state.operators.telegram)) {
          body.telegramBudgetStars = Number(state.telegramBudgetStars);
        }
        const result = await Api.post('/api/campaigns/' + id + '/retry', body);
        state.busy = false;
        if (this.route.id !== id || this.route.view !== 'campaign') return;
        if (result.ok) {
          this.setNotice('info', 'Создан черновик повтора.');
          location.hash = '#/campaigns/' + result.data.id;
        } else if (result.kind === 'network') {
          this.unknownWriteNotice();
        } else {
          this.setNotice('error', this.commandErrorText(result));
          this.loadCard(id);
        }
      },
      async runDelete() {
        const id = this.route.id;
        const r = await Api.del('/api/campaigns/' + id);
        this.dialog.busy = false;
        this.closeDialog();
        if (r.ok) {
          this.setNotice('info', 'Кампания удалена (204).');
          location.hash = '#/campaigns';
        } else if (r.kind === 'network') {
          this.unknownWriteNotice();
        } else {
          this.setNotice('error', this.commandErrorText(r));
          this.loadCard(id);
        }
      }
    },
    template: `
      <div>
      <header class="top">
        <div class="container top-inner">
          <a class="brand" href="#/campaigns">PackCall</a>
          <span class="tag" id="environment-badge">{{ environmentLabel }}</span>
          <nav aria-label="Разделы панели">
            <a id="nav-campaigns" href="#/campaigns" :aria-current="section === 'campaigns' ? 'page' : null">Кампании</a>
            <a id="nav-contacts" href="#/contacts" :aria-current="section === 'contacts' ? 'page' : null">Контакты</a>
          </nav>
        </div>
      </header>
      <main class="container" ref="main" tabindex="-1">
        <div v-if="notice.text" :class="['notice', notice.kind]" :role="notice.kind === 'error' ? 'alert' : 'status'" id="notice">
          <p>{{ notice.text }}</p>
          <button v-if="notice.refresh" type="button" class="outline compact" @click="refreshAfterUnknown">Перечитать состояние</button>
        </div>

        <section v-if="route.view === 'campaigns'">
          <div class="page-head">
            <h1>Кампании</h1>
            <a class="btn" id="new-campaign" href="#/campaigns/new">Новая кампания</a>
          </div>
          <p v-if="campaigns.loading && !campaigns.loaded" role="status">Загрузка…</p>
          <div v-if="campaigns.error" class="error-block" role="alert">
            <p>{{ campaigns.error }}</p>
            <button type="button" class="outline compact" @click="loadCampaigns()">Повторить чтение</button>
          </div>
          <template v-if="campaigns.loaded">
            <p v-if="campaigns.items.length === 0 && !campaigns.error" id="campaigns-empty">Кампаний пока нет.</p>
            <ul v-else class="rows" id="campaigns-list">
              <li v-for="c in campaigns.items" :key="c.id">
                <a class="row-link" :href="'#/campaigns/' + c.id">
                  <span class="row-name">{{ c.name }}<small>{{ c.messageText }}</small></span>
                  <span :class="['tag', campaignTagClass(c.status)]">{{ campaignStatusText(c.status) }}</span>
                  <span class="row-date">{{ fmtDate(c.createdAt) }}</span>
                </a>
              </li>
            </ul>
            <pager :page="campaigns.pageNumber" :page-size="campaigns.pageSize" :total-pages="campaigns.totalPages"
                   :total-count="campaigns.totalCount" :sizes="pageSizes" @change="changeCampaignsPage"></pager>
          </template>
        </section>

        <section v-if="route.view === 'campaign'">
          <a class="back" href="#/campaigns">← Кампании</a>
          <p v-if="card.loading && !card.loaded" role="status">Загрузка…</p>
          <div v-if="card.notFound" class="error-block" role="alert">
            <p>Кампания не найдена.</p>
            <a class="btn outline compact" href="#/campaigns">К списку кампаний</a>
          </div>
          <div v-if="card.error" class="error-block" role="alert">
            <p>{{ card.error }}</p>
            <button type="button" class="outline compact" @click="loadCard(route.id)">Повторить чтение</button>
          </div>
          <template v-if="card.data">
            <div class="page-head">
              <h1>{{ card.data.campaign.name }}</h1>
              <span :class="['tag', campaignTagClass(cardStatus)]">{{ campaignStatusText(cardStatus) }}</span>
              <span v-if="formingDuration" id="forming-duration" class="note">Формируется: {{ formingDuration }}</span>
            </div>
            <p v-if="card.data.campaign.parentCampaignId">
              <a :href="'#/campaigns/' + card.data.campaign.parentCampaignId">Предыдущая кампания в цепочке</a>
            </p>
            <div class="actions">
              <button type="button" class="outline" id="refresh-card" :disabled="card.loading" @click="refreshCard">Обновить</button>
              <button v-if="cardStatus === 'Forming'" type="button" id="cancel-forming" class="danger" @click="askCancel">Отменить формирование</button>
              <a v-if="cardStatus === 'Draft'" class="btn outline" :href="'#/campaigns/' + route.id + '/edit'">Изменить</a>
              <button v-if="cardStatus === 'Draft'" type="button" id="start-campaign" @click="askStart">Запустить</button>
              <button v-if="cardStatus === 'InProgress'" type="button" id="pause-campaign" @click="askPause">Приостановить</button>
              <button v-if="cardStatus === 'Paused'" type="button" id="resume-campaign" @click="askResume">Продолжить</button>
            </div>
            <div v-if="draft.conflictText !== null" class="error-block">
              <p>Несохранённый текст доступен для копирования:</p>
              <textarea id="unsaved-text" readonly rows="4">{{ draft.conflictText }}</textarea>
            </div>
            <div class="detail-grid">
              <section class="box">
                <h2>Сообщение</h2>
                <p class="msg">{{ card.data.campaign.messageText }}</p>
                <p v-if="cardStatus === 'Draft'" class="note">Черновик сохранён. Перед запуском проверьте адреса отправки.</p>
                <p v-if="cardStatus === 'Paused'" class="note">Начатые отправки могут завершиться во время паузы.</p>
              </section>
              <section class="box">
                <h2>Аудитория</h2>
                <dl class="facts">
                  <div><dt>Контакты</dt><dd>{{ formation.selectedContactCount }}</dd></div>
                  <div><dt>Каналы</dt><dd>{{ formation.channels.length ? formation.channels.join(', ') : 'Нет данных' }}</dd></div>
                  <div><dt>Создано отправок</dt><dd>{{ formation.createdDeliveryCount }}</dd></div>
                  <div><dt>Пропущено пар</dt><dd>{{ formation.skippedDeliveryCount === null ? 'Ещё неизвестно' : formation.skippedDeliveryCount }}</dd></div>
                  <div v-if="card.data.campaign.telegramBudgetStars > 0">
                    <dt>Резерв / бюджет Telegram</dt>
                    <dd>{{ card.data.campaign.telegramReservedStars }} / {{ card.data.campaign.telegramBudgetStars }} Stars</dd>
                  </div>
                </dl>
              </section>
            </div>
            <section class="box">
              <h2>Отправки</h2>
              <dl class="facts" v-if="summary">
                <div><dt>Прогресс доставок</dt><dd id="delivery-progress">{{ formatPercent(summary.deliveryProgressPercent) }}</dd></div>
                <div><dt>Охват контактов</dt><dd id="confirmed-reach">{{ summary.confirmedReachCount }} из {{ formation.plannedReachCount }} ({{ formatPercent(summary.reachPercent) }})</dd></div>
              </dl>
              <ul v-if="summary && summary.routeNotices.length" id="route-notices">
                <li v-for="notice in summary.routeNotices" :key="notice.channel + '/' + notice.operator" :data-reason="notice.reason">
                  {{ channelLabel(notice.channel) }}<template v-if="notice.operator"> / {{ notice.operator }}</template>.
                  {{ routeNotice(notice.reason) }}
                </li>
              </ul>
              <p v-if="retryFullyCancelled" id="retry-not-needed">Повторная отправка не потребовалась.</p>
              <ul v-if="retryBases.length" id="retry-cancellation-bases">
                <li v-for="basis in retryBases" :key="basis.deliveryId">
                  Подтверждение для {{ basis.deliveryCount }} доставок:
                  <a v-if="basis.campaignId" :href="'#/campaigns/' + basis.campaignId">кампания с подтверждённым приёмом</a>
                  <span v-else>{{ basis.deliveryId }}</span>
                </li>
              </ul>
              <p v-if="stats.total === 0" id="no-deliveries">Отправок нет.</p>
              <template v-else>
                <div class="stats">
                  <div><span class="note">Всего</span><strong>{{ stats.total }}</strong></div>
                  <div><span class="note">В очереди</span><strong>{{ stats.waiting }}</strong></div>
                  <div><span class="note">В работе</span><strong>{{ stats.inProgress }}</strong></div>
                  <div><span class="note">Принято оператором</span><strong>{{ stats.sent }}</strong></div>
                  <div><span class="note">Ошибка</span><strong>{{ stats.failed }}</strong></div>
                  <div><span class="note">Исход неизвестен</span><strong>{{ stats.unknown }}</strong></div>
                  <div><span class="note">Отменено</span><strong>{{ stats.cancelled }}</strong></div>
                </div>
              </template>
            </section>
            <details v-if="canRetry" class="box" id="campaign-retry" @toggle="openRetry">
              <summary>Подготовить повтор</summary>
              <form @submit.prevent="createRetry">
                <div class="picks">
                  <label><input id="retry-failed" type="checkbox" v-model="retry.failed"> Ошибки ({{ stats.failed }})</label>
                  <label><input id="retry-unknown" type="checkbox" v-model="retry.unknown"> Неизвестный исход ({{ stats.unknown }})</label>
                </div>
                <p v-if="retry.unknown" id="retry-unknown-warning" role="status">При неизвестном исходе адресат может получить сообщение повторно.</p>
                <p v-if="operatorCatalog.loading" role="status">Загрузка операторов…</p>
                <div v-if="operatorCatalog.error" class="error-block">
                  <p>{{ operatorCatalog.error }}</p>
                  <button type="button" class="outline compact" @click="loadOperators">Обновить список операторов</button>
                </div>
                <template v-for="key in formation.channels" :key="key">
                  <label :for="'retry-operator-' + key">Оператор · {{ channelLabel(key) }}</label>
                  <select :id="'retry-operator-' + key" v-model="retry.operators[key]">
                    <option value="">Сохранить маршрут</option>
                    <option v-for="name in operatorOptions(key)" :key="name" :value="name">{{ operatorLabel(key, name) }}</option>
                  </select>
                </template>
                <template v-if="formation.channels.includes('telegram') && telegramPaid(retry.operators.telegram)">
                  <label for="retry-telegram-stars">Бюджет Telegram, Stars</label>
                  <input id="retry-telegram-stars" type="number" step="0.1" min="0" v-model="retry.telegramBudgetStars">
                </template>
                <button type="submit" id="create-retry" :disabled="retry.busy || (!retry.failed && !retry.unknown)">Создать черновик</button>
              </form>
            </details>
            <div class="danger-zone" v-if="canDelete">
              <button type="button" class="danger" id="delete-campaign" @click="askDelete">Удалить кампанию</button>
            </div>
          </template>
        </section>

        <section v-if="route.view === 'contacts'">
          <div class="page-head">
            <h1>Контакты</h1>
            <div class="page-head-actions">
              <a class="btn outline" id="import-contacts" href="#/contacts/import">Импорт</a>
              <a class="btn" id="new-contact" href="#/contacts/new">Новый контакт</a>
            </div>
          </div>
          <p v-if="contacts.loading && !contacts.loaded" role="status">Загрузка…</p>
          <div v-if="contacts.error" class="error-block" role="alert">
            <p>{{ contacts.error }}</p>
            <button type="button" class="outline compact" @click="loadContacts()">Повторить чтение</button>
          </div>
          <div class="filter-bar">
            <label>Поиск
              <input id="contacts-search" type="search" v-model="contacts.search" placeholder="Имя, email или chat ID"
                     autocomplete="off" @change="searchContacts" @keydown.enter.prevent="searchContacts">
            </label>
            <label>Канал
              <select id="contacts-channel" v-model="contacts.channel" @change="searchContacts">
                <option value="">Все</option>
                <option v-for="key in channels.list" :key="key" :value="key">{{ channelLabel(key) }}</option>
              </select>
            </label>
            <label>Подписка
              <select id="contacts-subscription" v-model="contacts.subscription" @change="searchContacts">
                <option value="">Все состояния</option>
                <option value="true">Активна</option>
                <option value="false">Нет активной</option>
              </select>
            </label>
          </div>
          <template v-if="contacts.loaded">
            <p v-if="contacts.items.length === 0 && !contacts.error">{{ contacts.search.trim() || contacts.channel || contacts.subscription ? 'Ничего не найдено. Измените запрос.' : 'Контактов пока нет.' }}</p>
            <ul v-else class="rows" id="contacts-list">
              <li v-for="c in contacts.items" :key="c.id">
                <a class="row-link" :href="'#/contacts/' + c.id">
                  <span class="row-name">{{ c.displayName || (c.channels && c.channels.length ? c.channels[0].address : 'Без имени') }}</span>
                  <span class="row-date address">{{ (c.channels || []).map(x => x.address).join(' · ') }}</span>
                </a>
              </li>
            </ul>
            <pager :page="contacts.pageNumber" :page-size="contacts.pageSize" :total-pages="contacts.totalPages"
                   :total-count="contacts.totalCount" :sizes="pageSizes" @change="changeContactsPage"></pager>
          </template>
        </section>

        <section v-if="route.view === 'contacts-import'" class="limit">
          <a class="back" href="#/contacts">← Контакты</a>
          <h1>Импорт контактов</h1>
          <div class="box">
            <label for="import-file">Файл JSON или CSV</label>
            <input id="import-file" type="file" accept=".json,.csv,application/json,text/csv"
                   :disabled="contactImport.busy" @change="onImportFile">
            <p class="note">JSON: массив записей вида {"displayName":"Имя","channels":[{"channel":"email","address":"адрес"}]}.
              CSV: заголовок displayName,email,telegram; пустая клетка означает отсутствие адреса.
              Номера записей считаются от первой записи файла; пакеты до 10 000 отправляются последовательно.</p>
            <p v-if="contactImport.parseError" class="error" role="alert" id="import-parse-error">{{ contactImport.parseError }}</p>
            <template v-if="contactImport.packetList.length">
              <p id="import-summary">Файл: {{ contactImport.fileName }}. Записей: {{ contactImport.records.length }}. Пакетов: {{ contactImport.packetList.length }}.</p>
              <div class="form-actions">
                <button type="button" id="run-import" :disabled="contactImport.busy" @click="runImport">
                  {{ contactImport.busy ? 'Импорт…' : (contactImport.interrupted ? 'Продолжить импорт' : 'Импортировать') }}
                </button>
              </div>
            </template>
            <p v-if="contactImport.busy" role="status" id="import-progress">Пакет {{ contactImport.nextPacket + 1 }} из {{ contactImport.packetList.length }}…</p>
            <div v-if="contactImport.error" class="error-block" role="alert" id="import-error">
              <p>{{ contactImport.error }}</p>
            </div>
            <template v-if="contactImport.done || contactImport.interrupted">
              <p id="import-result">Сохранено контактов: {{ contactImport.importedCount }}. Пропущено записей: {{ contactImport.skipped.length }}.{{ contactImport.done ? ' Импорт завершён.' : ' Импорт не завершён.' }}</p>
              <table v-if="contactImport.skipped.length" id="import-skipped">
                <thead><tr><th>№ записи</th><th>Исходные значения</th><th>Причины</th></tr></thead>
                <tbody>
                  <tr v-for="s in contactImport.skipped" :key="s.recordNumber">
                    <td>{{ s.recordNumber }}</td>
                    <td>{{ s.contact ? (s.contact.displayName ? s.contact.displayName + ' · ' : '') + importAddressText(s.contact) : '—' }}</td>
                    <td>{{ s.reasons.join(' ') }}</td>
                  </tr>
                </tbody>
              </table>
            </template>
          </div>
        </section>

        <section v-if="route.view === 'contact' || route.view === 'contact-new'" class="limit">
          <a class="back" href="#/contacts">← Контакты</a>
          <h1>{{ route.view === 'contact' ? 'Контакт' : 'Новый контакт' }}</h1>
          <p v-if="contactForm.loading" role="status">Загрузка…</p>
          <div v-if="contactForm.notFound" class="error-block" role="alert">
            <p>Контакт не найден.</p>
            <a class="btn outline compact" href="#/contacts">К списку контактов</a>
          </div>
          <div v-if="contactForm.error" class="error-block" role="alert">
            <p>{{ contactForm.error }}</p>
            <button type="button" class="outline compact" @click="loadContact(route.id)">Повторить чтение</button>
          </div>
          <div v-if="channels.error" class="error-block" role="alert">
            <p>Каталог каналов недоступен: {{ channels.error }}</p>
            <button type="button" class="outline compact" @click="loadChannels()">Повторить чтение</button>
          </div>
          <form v-if="contactForm.ready" class="box" @submit.prevent="saveContact" novalidate>
            <label for="contact-name">Имя</label>
            <input id="contact-name" v-model="contactForm.displayName" :readonly="route.view === 'contact'" maxlength="255" autocomplete="off">
            <p v-if="contactFieldError('displayName')" class="field-error" role="alert">{{ contactFieldError('displayName') }}</p>
            <template v-for="key in contactChannelKeys" :key="key">
              <label :for="'contact-channel-' + key">{{ channelLabel(key) }}</label>
              <input :id="'contact-channel-' + key" v-model="contactForm.addresses[key]" type="text" autocomplete="off">
            </template>
            <p v-if="contactChannelsErrors" class="field-error" role="alert">{{ contactChannelsErrors }}</p>
            <p v-if="route.view === 'contact'" class="note">Сохраняется весь набор адресов. Удалите значение, чтобы убрать адрес из контакта. Существующие отправки сохранят прежние адреса.</p>
            <p v-if="contactForm.generalError" class="error" role="alert">{{ contactForm.generalError }}</p>
            <div class="form-actions">
              <a class="btn outline" href="#/contacts">Отмена</a>
              <button type="submit" id="save-contact" :disabled="contactForm.busy">{{ contactForm.busy ? 'Сохранение…' : 'Сохранить' }}</button>
            </div>
          </form>
        </section>

        <section v-if="route.view === 'campaign-new' || route.view === 'campaign-edit'" class="limit">
          <a class="back" :href="route.view === 'campaign-edit' ? '#/campaigns/' + route.id : '#/campaigns'">← {{ route.view === 'campaign-edit' ? 'К черновику' : 'Кампании' }}</a>
          <h1>{{ route.view === 'campaign-edit' ? 'Изменить черновик' : 'Новая кампания' }}</h1>
          <p v-if="draft.loading" role="status">Загрузка…</p>
          <div v-if="draft.notFound" class="error-block" role="alert">
            <p>Кампания не найдена.</p>
            <a class="btn outline compact" href="#/campaigns">К списку кампаний</a>
          </div>
          <div v-if="draft.error" class="error-block" role="alert">
            <p>{{ draft.error }}</p>
            <button type="button" class="outline compact" @click="loadDraftForEdit(route.id)">Повторить чтение</button>
          </div>
          <form v-if="draft.ready" class="box" @submit.prevent="saveDraft" novalidate>
            <label for="campaign-name">Название</label>
            <input id="campaign-name" v-model="draft.name" maxlength="255" autocomplete="off">
            <p v-if="draftFieldError('name')" class="field-error" role="alert">{{ draftFieldError('name') }}</p>
            <label for="campaign-text">Текст сообщения</label>
            <textarea id="campaign-text" v-model="draft.messageText" :readonly="draft.isRetry" rows="5"></textarea>
            <p v-if="draftFieldError('messageText')" class="field-error" role="alert">{{ draftFieldError('messageText') }}</p>
            <template v-if="route.view === 'campaign-new'">
              <h2>Каналы</h2>
              <p v-if="channels.loading && !channels.loaded" role="status">Загрузка каталога…</p>
              <div v-if="channels.error" class="error-block" role="alert">
                <p>Каталог каналов недоступен: {{ channels.error }}</p>
                <button type="button" class="outline compact" @click="loadChannels()">Повторить чтение</button>
              </div>
              <div class="picks">
                <label v-for="key in channels.list" :key="key" class="pick">
                  <input type="checkbox" :id="'channel-' + key" :value="key" v-model="draft.channels"> {{ channelLabel(key) }}
                </label>
              </div>
              <p v-if="draftFieldError('channels')" class="field-error" role="alert">{{ draftFieldError('channels') }}</p>
              <details v-if="draft.channels.length > 0" id="operators-details" :open="draft.operatorsOpen" @toggle="draft.operatorsOpen = $event.target.open">
                <summary>Выбор оператора</summary>
                <p class="note">Авто — единственный настроенный оператор.</p>
                <p v-if="draftFieldError('operators')" class="field-error" role="alert">{{ draftFieldError('operators') }}</p>
                <p v-if="operatorCatalog.loading && !operatorCatalog.loaded" role="status">Загрузка каталога…</p>
                <div v-if="operatorCatalog.error" class="error-block" role="alert">
                  <p>Каталог операторов недоступен: {{ operatorCatalog.error }}</p>
                  <button type="button" class="outline compact" @click="loadOperators()">Повторить чтение</button>
                </div>
                <template v-for="key in draft.channels" :key="key">
                  <label :for="'operator-' + key">Оператор · {{ channelLabel(key) }}</label>
                  <select :id="'operator-' + key" v-model="draft.operators[key]">
                    <option value="">Авто</option>
                    <option v-for="name in operatorOptions(key)" :key="name" :value="name">{{ operatorLabel(key, name) }}</option>
                  </select>
                </template>
              </details>
              <template v-if="draft.channels.includes('telegram') && telegramPaid(draft.operators.telegram)">
                <label for="telegram-stars">Бюджет Telegram, Stars</label>
                <input id="telegram-stars" type="number" step="0.1" min="0" v-model="draft.telegramBudgetStars">
                <p v-if="draftFieldError('telegramBudgetStars')" class="field-error" role="alert">{{ draftFieldError('telegramBudgetStars') }}</p>
              </template>
              <h2>Контакты</h2>
              <div class="picks">
                <label class="pick"><input type="radio" name="selection" id="selection-manual" value="manual" v-model="draft.selection"> Выбрать вручную</label>
                <label class="pick"><input type="radio" name="selection" id="selection-all" value="all" v-model="draft.selection"> Все контакты</label>
              </div>
              <p v-if="draftFieldError('selection') || draftFieldError('contactIds')" class="field-error" role="alert">{{ draftFieldError('selection') }} {{ draftFieldError('contactIds') }}</p>
              <div v-if="draft.selection === 'manual'" id="contact-picker">
                <p class="note" id="picked-count">Выбрано контактов: {{ pickedCount }}</p>
                <div class="filter-bar">
                  <label>Поиск
                    <input id="picker-search" type="search" v-model="picker.search" placeholder="Имя, email или chat ID"
                           autocomplete="off" @change="searchPicker" @keydown.enter.prevent="searchPicker">
                  </label>
                  <label>Канал
                    <select id="picker-channel" v-model="picker.channel" @change="searchPicker">
                      <option value="">Все</option>
                      <option v-for="key in channels.list" :key="key" :value="key">{{ channelLabel(key) }}</option>
                    </select>
                  </label>
                  <label>Подписка
                    <select id="picker-subscription" v-model="picker.subscription" @change="searchPicker">
                      <option value="">Все состояния</option>
                      <option value="true">Активна</option>
                      <option value="false">Нет активной</option>
                    </select>
                  </label>
                </div>
                <p v-if="picker.loading && !picker.loaded" role="status">Загрузка…</p>
                <p v-if="picker.loaded && picker.totalCount === 0 && !picker.error && (picker.search.trim() || picker.channel || picker.subscription)">Ничего не найдено. Измените запрос.</p>
                <p v-else-if="picker.loaded && picker.totalCount === 0 && !picker.error">Контактов пока нет. Добавьте их в разделе <a href="#/contacts">Контакты</a>.</p>
                <div v-if="picker.error" class="error-block" role="alert">
                  <p>{{ picker.error }}</p>
                  <button type="button" class="outline compact" @click="loadPicker()">Повторить чтение</button>
                </div>
                <div class="picks" v-if="picker.loaded">
                  <label v-for="c in picker.items" :key="c.id" class="pick">
                    <input type="checkbox" :checked="!!draft.picked[c.id]" @change="togglePick(c.id, $event.target.checked)">
                    <span>{{ contactLabel(c) }}</span>
                  </label>
                </div>
                <pager :page="picker.pageNumber" :page-size="picker.pageSize" :total-pages="picker.totalPages"
                       :total-count="picker.totalCount" :sizes="pageSizes" @change="changePickerPage"></pager>
              </div>
              <p v-else class="note">Будут включены все контакты базы на момент создания.</p>
            </template>
            <p v-else class="note">Контакты, каналы и адреса зафиксированы при создании.</p>
            <p v-if="draft.generalError" class="error" role="alert">{{ draft.generalError }}</p>
            <div class="form-actions">
              <a class="btn outline" :href="route.view === 'campaign-edit' ? '#/campaigns/' + route.id : '#/campaigns'">Отмена</a>
              <button type="submit" id="save-draft" :disabled="draft.busy">{{ draft.busy ? 'Сохранение…' : (route.view === 'campaign-edit' ? 'Сохранить' : 'Создать черновик') }}</button>
            </div>
          </form>
        </section>
      </main>
      <dialog ref="dialog" aria-labelledby="dialog-title">
        <h2 id="dialog-title">{{ dialog.title }}</h2>
        <p v-for="(line, i) in dialog.lines" :key="i" class="dialog-line">{{ line }}</p>
        <div class="dialog-actions">
          <button type="button" class="outline" :disabled="dialog.busy" @click="closeDialog">Отмена</button>
          <button type="button" :class="dialog.danger ? 'danger' : ''" id="dialog-confirm" :disabled="dialog.busy" @click="confirmDialog">{{ dialog.busy ? 'Выполняется…' : dialog.confirmLabel }}</button>
        </div>
      </dialog>
      </div>`
  });
  app.mount('#app');
})();
