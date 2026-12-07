(() => {
  if (window !== window.top) return;
  const host = window.chrome?.webview;
  if (!host) return;

  const send = (action, peer = null) => host.postMessage({ action, peer });
  let sheet, historyView, closeTimer = 0;
  const layoutStorage = 'windcontrol.drawer.layout.v1';
  const layouts = { chat: {}, tools: {} };
  let drawer = layouts.tools, gesture = null;
  try {
    const saved = JSON.parse(localStorage.getItem(layoutStorage) ?? '{}');
    for (const kind of Object.keys(layouts)) {
      for (const key of ['x', 'y', 'width', 'height']) {
        const value = saved?.[kind]?.[key];
        if (typeof value === 'number' && Number.isFinite(value)) layouts[kind][key] = value;
      }
    }
  } catch (_) {}

  const clamp = (value, min, max) => Math.max(min, Math.min(Math.max(min, max), value));

  function applyGeometry() {
    const maxWidth = window.innerWidth - 16, maxHeight = window.innerHeight - 16;
    const moved = Number.isFinite(drawer.x) && Number.isFinite(drawer.y);
    sheet.toggleAttribute('data-floating', moved);
    sheet.toggleAttribute('data-sized', Number.isFinite(drawer.height));
    sheet.style.width = Number.isFinite(drawer.width) ? clamp(drawer.width, Math.min(238, maxWidth), maxWidth) + 'px' : '';
    sheet.style.height = Number.isFinite(drawer.height) && !sheet.dataset.compact ?
      clamp(drawer.height, Math.min(176, maxHeight), maxHeight) + 'px' : '';
    if (moved) {
      sheet.style.left = clamp(drawer.x, 8, window.innerWidth - sheet.offsetWidth - 8) + 'px';
      sheet.style.top = clamp(drawer.y, 8, window.innerHeight - sheet.offsetHeight - 8) + 'px';
    } else {
      sheet.style.left = '';
      sheet.style.top = '';
    }
  }

  function rememberGeometry() {
    try { localStorage.setItem(layoutStorage, JSON.stringify(layouts)); } catch (_) {}
  }

  function registerGeometry(target, resizing) {
    target.addEventListener('pointerdown', event => {
      if (event.button !== 0 || !event.isPrimary || sheet.dataset.awaiting ||
          (!resizing && event.target.closest('button'))) return;
      event.preventDefault();
      const box = sheet.getBoundingClientRect(), floating = sheet.hasAttribute('data-floating');
      gesture = { target, resizing, floating, x: event.clientX, y: event.clientY, box,
        fromBottom: !floating && window.innerWidth < 590 };
      sheet.dataset.adjusting = resizing ? 'size' : 'move';
      target.setPointerCapture(event.pointerId);
    });
    target.addEventListener('pointermove', event => {
      if (gesture?.target !== target || !target.hasPointerCapture(event.pointerId)) return;
      const dx = event.clientX - gesture.x, dy = event.clientY - gesture.y, { box } = gesture;
      if (resizing) {
        const maxWidth = (gesture.floating ? window.innerWidth - box.left : box.right) - 8;
        const maxHeight = (gesture.fromBottom ? box.bottom : window.innerHeight - box.top) - 8;
        drawer.width = clamp(box.width + (gesture.floating ? dx : -dx), Math.min(238, maxWidth), maxWidth);
        drawer.height = clamp(box.height + (gesture.fromBottom ? -dy : dy), Math.min(176, maxHeight), maxHeight);
      } else {
        if (!gesture.floating && Math.abs(dx) + Math.abs(dy) < 3) return;
        drawer.x = clamp(box.left + dx, 8, window.innerWidth - box.width - 8);
        drawer.y = clamp(box.top + dy, 8, window.innerHeight - box.height - 8);
      }
      layoutDialog();
    });
    function end() {
      if (gesture?.target !== target) return;
      gesture = null;
      delete sheet.dataset.adjusting;
      rememberGeometry();
    }
    target.addEventListener('pointerup', end);
    target.addEventListener('pointercancel', end);
    target.addEventListener('lostpointercapture', end);
  }

  function element(tag, text, className) {
    const node = document.createElement(tag);
    if (text) node.textContent = text;
    if (className) node.className = className;
    return node;
  }

  function button(label, action, className) {
    const control = element('button', label, className);
    control.type = action ? 'button' : 'submit';
    if (action) control.addEventListener('click', action);
    return control;
  }

  function queueStatus(message, dialogId) {
    const status = element('div', message.sending ? 'Отправляется' : 'В очереди', 'sheet-pending');
    if (!message.sending) {
      const cancel = button('Отменить', () => {
        cancel.disabled = true;
        host.postMessage({ action: 'cancel-queued', requestId: dialogId, peer: message.peer, messageId: message.id });
        window.setTimeout(() => { cancel.disabled = false; }, 750);
      }, 'sheet-queue-cancel');
      cancel.setAttribute('aria-label', 'Отменить отправку: ' + message.text);
      status.append(cancel);
    }
    return status;
  }

  function closeDialog() {
    if (!sheet?.open || sheet.dataset.closing) return;
    gesture = null;
    delete sheet.dataset.adjusting;
    delete sheet.dataset.awaiting;
    sheet.dataset.closing = 'yes';
    historyView = null;
    document.documentElement.classList.remove('wind-drawer-open');
    closeTimer = window.setTimeout(() => {
      sheet.close();
      sheet.replaceChildren();
      delete sheet.dataset.closing;
    }, 175);
  }

  function layoutDialog() {
    if (!sheet?.open || sheet.dataset.closing) return;
    const root = document.documentElement;
    applyGeometry();
    if (sheet.hasAttribute('data-floating') || sheet.dataset.compact) {
      root.classList.remove('wind-drawer-open');
      return;
    }
    const box = sheet.getBoundingClientRect();
    const radius = Math.min(window.innerWidth, window.innerHeight) * 0.26;
    const bottom = window.innerWidth < 590;
    // Keep the sphere centered in the available part of the window without reallocating its render targets.
    const shiftX = bottom ? 0 : Math.max(0, window.innerWidth / 2 + radius + 16 - (window.innerWidth - box.width - 14));
    const shiftY = bottom ? Math.min(window.innerHeight * 0.22, Math.max(0, window.innerHeight / 2 + radius -
      (window.innerHeight - box.height - 12))) : 0;
    root.style.setProperty('--wind-drawer-x', -shiftX.toFixed(1) + 'px');
    root.style.setProperty('--wind-drawer-y', -shiftY.toFixed(1) + 'px');
    root.classList.add('wind-drawer-open');
  }
  window.addEventListener('resize', layoutDialog);

  function showDialog(data, portrait) {
    const chat = data.mode === 'chat';
    const continuing = sheet?.open && (sheet.dataset.closing || chat && sheet.dataset.awaiting === 'chat');
    if (sheet?.open && !continuing) return;
    if (!sheet) {
      sheet = document.body.appendChild(element('dialog', '', 'wind-sheet'));
      new ResizeObserver(layoutDialog).observe(sheet);
    }
    window.clearTimeout(closeTimer);
    delete sheet.dataset.closing;
    delete sheet.dataset.awaiting;
    delete sheet.dataset.compact;
    sheet.removeAttribute('aria-busy');
    sheet.classList.toggle('chat', chat);
    sheet.classList.toggle('danger', data.danger === true);
    drawer = chat ? layouts.chat : layouts.tools;
    const title = element('h2', data.title);
    title.id = 'wind-sheet-title';
    sheet.setAttribute('aria-labelledby', title.id);
    const header = element('header', '', 'sheet-header');
    const heading = element('div', '', 'sheet-heading');
    const orb = element('canvas', '', 'sheet-orb');
    orb.width = orb.height = 88;
    orb.setAttribute('aria-hidden', 'true');
    const close = button('×', () => reply({ cancelled: true }), 'sheet-close');
    close.setAttribute('aria-label', 'Закрыть');
    const collapse = button('−', () => {
      const compact = !sheet.dataset.compact;
      if (compact) sheet.dataset.compact = 'yes';
      else delete sheet.dataset.compact;
      collapse.textContent = compact ? '+' : '−';
      collapse.setAttribute('aria-expanded', String(!compact));
      collapse.setAttribute('aria-label', compact ? 'Развернуть панель' : 'Свернуть панель');
      layoutDialog();
    }, 'sheet-close');
    collapse.setAttribute('aria-label', 'Свернуть панель');
    collapse.setAttribute('aria-expanded', 'true');
    const windowButtons = element('div', '', 'sheet-window-buttons');
    windowButtons.append(collapse, close);
    if (chat) heading.append(element('div', 'Переписка', 'sheet-context'));
    heading.append(title);
    header.append(orb, heading, windowButtons);
    const form = element('form', '', 'sheet-content');
    const grip = element('button', '', 'sheet-resize');
    grip.type = 'button';
    grip.setAttribute('aria-label', 'Изменить размер панели');
    grip.title = 'Перетащите угол, чтобы изменить размер';
    sheet.replaceChildren(header, form, grip);
    registerGeometry(header, false);
    registerGeometry(grip, true);
    grip.addEventListener('keydown', event => {
      const keys = { ArrowLeft: [-16, 0], ArrowRight: [16, 0], ArrowUp: [0, -16], ArrowDown: [0, 16] };
      const delta = keys[event.key];
      if (!delta) return;
      event.preventDefault();
      drawer.width = sheet.offsetWidth + delta[0];
      drawer.height = sheet.offsetHeight + delta[1];
      layoutDialog();
      rememberGeometry();
    });
    portrait(orb);
    if (data.detail) form.append(element('p', data.detail, chat ? 'sheet-error' : 'sheet-description'));
    sheet.oncancel = event => {
      event.preventDefault();
      reply({ cancelled: true });
    };
    function reply(result = {}) {
      if (!sheet.open || sheet.dataset.awaiting || sheet.dataset.closing) return;
      if (chat && !result.cancelled) {
        sheet.dataset.awaiting = 'chat';
        sheet.setAttribute('aria-busy', 'true');
        form.inert = true;
        close.disabled = true;
      } else closeDialog();
      host.postMessage({ action: 'dialog-result', requestId: data.id, ...result });
    }
    let input, focus;
    let submit = () => reply({ value: input?.value ?? '' });
    const actions = element('div', '', 'sheet-actions');
    const primary = button(data.action ?? 'Готово', null, data.danger ? 'sheet-primary danger' : 'sheet-primary');
    if (data.mode !== 'info' && data.mode !== 'outbox' && !chat)
      actions.append(button('Отмена', () => reply({ cancelled: true }), 'sheet-quiet'));

    if (data.mode === 'name') {
      input = element('input');
      input.setAttribute('aria-label', data.title);
      input.required = true;
      input.maxLength = 64;
      input.value = data.value ?? '';
      form.append(input);
      focus = input;
    } else if (data.mode === 'note') {
      input = element('textarea');
      input.setAttribute('aria-label', 'Сообщение владельцу');
      input.placeholder = 'Написать сообщение…';
      input.required = true;
      input.maxLength = 16000;
      form.append(input);
      focus = input;
    } else if (data.mode === 'choice') {
      const list = element('div', '', 'sheet-options');
      data.options.forEach((text, index) => {
        const label = element('label', '', 'sheet-option');
        const radio = element('input');
        radio.type = 'radio';
        radio.name = 'choice';
        radio.value = String(index);
        radio.checked = index === 0;
        const marker = element('span', '', 'sheet-choice-marker');
        marker.setAttribute('aria-hidden', 'true');
        label.append(radio, marker, element('span', text));
        list.append(label);
        if (index === 0) focus = radio;
      });
      form.append(list);
      submit = () => reply({ value: new FormData(form).get('choice') });
    } else if (data.mode === 'outbox') {
      const list = element('div', '', 'sheet-history');
      list.setAttribute('aria-label', 'Исходящие отправки');
      list.setAttribute('role', 'list');
      list.tabIndex = 0;
      form.append(list);
      const navigate = direction => host.postMessage({ action: 'outbox-page', requestId: data.id, value: direction });
      const previous = button('← Назад', () => navigate('previous'), 'sheet-quiet');
      const more = button('Дальше →', () => navigate('next'), 'sheet-quiet');
      previous.hidden = more.hidden = true;
      actions.append(previous, more);
      let fingerprint;
      historyView = {
        id: data.id,
        render(items, page) {
          previous.hidden = !page.previous;
          more.hidden = !page.more;
          const current = JSON.stringify(items);
          if (current === fingerprint) return;
          fingerprint = current;
          if (!items?.length) { list.replaceChildren(element('p', 'Очередь пуста.', 'sheet-empty')); return; }
          list.replaceChildren(...items.map(message => {
            const row = element('div', '', 'sheet-entry mine' + (message.kind === 'file' ? ' sheet-file' : ''));
            row.setAttribute('role', 'listitem');
            const content = element('div', '', 'sheet-entry-content');
            content.append(element('span', message.text, 'sheet-entry-text'),
              element('small', message.recipient, 'sheet-attachment-size'));
            row.append(element('span', '', 'sheet-entry-mark ' + (message.kind === 'file' ? 'file' : '')),
              content, queueStatus(message, data.id));
            return row;
          }));
        }
      };
    } else if (chat) {
      const history = element('div', '', 'sheet-history');
      history.setAttribute('aria-label', 'История сообщений');
      history.setAttribute('role', 'log');
      history.tabIndex = 0;
      input = element('textarea');
      input.setAttribute('aria-label', 'Сообщение');
      input.placeholder = data.streaming ? 'Следующий фрагмент…' : 'Написать сообщение…';
      input.maxLength = 16000;
      input.value = data.value ?? '';
      const compose = element('div', '', 'sheet-compose');
      submit = () => {
        if (input.value.trim()) reply({ value: input.value, extra: data.streaming ? 'stream' : 'send' });
      };
      historyView = {
        id: data.id,
        rows: new Map(),
        render(items, first = false) {
          const atBottom = history.scrollHeight - history.scrollTop - history.clientHeight < 28;
          const previousScroll = history.scrollTop;
          const next = new Map();
          if (!items?.length) {
            history.replaceChildren(element('p', 'Здесь появятся сообщения и файлы.', 'sheet-empty'));
            this.rows.clear();
            return;
          }
          for (const message of items) {
            const fingerprint = JSON.stringify(message);
            let record = this.rows.get(message.id);
            if (record?.fingerprint !== fingerprint) {
              const outgoing = message.area !== 'received', file = message.kind === 'file';
              const tone = outgoing ? ' mine' : '';
              const row = element('article', '', 'sheet-entry' + tone + (file ? ' sheet-file' : ''));
              const mark = element('span', '', 'sheet-entry-mark ' + (file ? 'file' : message.secret ? 'locked' : 'message'));
              mark.setAttribute('aria-label', outgoing ? 'Исходящее' : 'Входящее');
              const text = element('div', '', 'sheet-entry-content');
              text.append(element('span', message.text, 'sheet-entry-text'));
              if (file && Number.isFinite(message.bytes)) text.append(element('small', formatSize(message.bytes), 'sheet-attachment-size'));
              const time = element('time', message.time);
              const status = element('div', '', 'sheet-entry-state');
              status.append(time);
              if (message.area === 'pending') status.append(queueStatus(message, data.id));
              row.append(mark, text, status);
              if (message.secret) {
                const reveal = element('details', '', 'sheet-secret');
                reveal.append(element('summary', 'Открыть'));
                const pass = element('input');
                pass.type = 'password';
                pass.autocomplete = 'off';
                pass.maxLength = 256;
                pass.setAttribute('aria-label', 'Пароль полученного сообщения');
                const open = () => {
                  if (pass.value) reply({ value: input.value, extra: 'reveal', password: pass.value, messageId: message.id });
                };
                pass.addEventListener('keydown', event => {
                  if (event.key === 'Enter') { event.preventDefault(); open(); }
                });
                reveal.append(pass, button('Раскрыть', open, 'sheet-quiet'));
                text.append(reveal);
              }
              record = { fingerprint, row };
            }
            next.set(message.id, record);
          }
          let cursor = history.firstChild;
          for (const { row } of next.values()) {
            if (cursor === row) cursor = cursor.nextSibling;
            else history.insertBefore(row, cursor);
          }
          while (cursor) {
            const remove = cursor;
            cursor = cursor.nextSibling;
            remove.remove();
          }
          this.rows = next;
          history.scrollTop = first || atBottom ? history.scrollHeight : previousScroll;
        }
      };
      form.append(history);
      if (data.revealed) form.append(element('div', data.revealed, 'sheet-reveal'));
      actions.prepend(button('Прикрепить', () => reply({ value: input.value, extra: 'file' }), 'sheet-quiet sheet-attach'));
      compose.append(input, actions);
      form.append(compose);
      historyView.render(data.history, true);
      focus = input;
    }
    if (chat || data.mode === 'note') {
      input.addEventListener('keydown', event => {
        if (event.key !== 'Enter' || event.shiftKey || event.isComposing || event.keyCode === 229) return;
        event.preventDefault();
        if (!event.repeat) form.requestSubmit();
      });
    }
    actions.append(primary);
    if (!chat) form.append(actions);
    form.addEventListener('submit', event => { event.preventDefault(); submit(); });
    if (!continuing) sheet.show();
    layoutDialog();
    const history = sheet.querySelector('.sheet-history');
    if (history) history.scrollTop = history.scrollHeight;
    (focus ?? primary).focus();
    if (data.mode === 'name') input.select();
  }

  function formatSize(bytes) {
    if (bytes < 1024) return bytes + ' Б';
    if (bytes < 1024 ** 2) return (bytes / 1024).toLocaleString('ru-RU', { maximumFractionDigits: 1 }) + ' КБ';
    if (bytes < 1024 ** 3) return (bytes / 1024 ** 2).toLocaleString('ru-RU', { maximumFractionDigits: 1 }) + ' МБ';
    return (bytes / 1024 ** 3).toLocaleString('ru-RU', { maximumFractionDigits: 1 }) + ' ГБ';
  }

  let failed = false;
  function showFailure(message) {
    if (failed) return;
    failed = true;
    const panel = document.createElement('section');
    panel.className = 'organism-fallback';
    panel.setAttribute('role', 'alert');
    const text = document.createElement('p');
    text.textContent = message;
    panel.append(text);
    for (const [label, action] of [
      ['Перезапустить', () => location.reload()],
      ['Устройства', () => send('devices')]
    ]) {
      const button = document.createElement('button');
      button.className = 'mini-btn';
      button.textContent = label;
      button.addEventListener('click', action);
      panel.append(button);
    }
    document.body.append(panel);
    send('render-error');
  }
  window.addEventListener('error', () => showFailure('Не удалось отрисовать сеть.'));

  const unit = n => Math.max(0, Math.min(1, n));
  const memoryKey = 'windcontrol.organism.memory.v1';
  const halfLives = { familiarity: 22 * 3600, fatigue: 2.5 * 3600 };
  const memory = { familiarity: 0, fatigue: 0 };
  let memoryAt = Date.now(), changed = false;

  function decayMemory(now) {
    const elapsed = Math.max(0, (now - memoryAt) / 1000);
    memoryAt = now;
    for (const field in memory) memory[field] *= 2 ** (-elapsed / halfLives[field]);
  }

  try {
    const saved = JSON.parse(localStorage.getItem(memoryKey) ?? '{}');
    if (Number.isFinite(saved.at)) {
      memoryAt = Math.min(Date.now(), saved.at);
      for (const field in memory) if (Number.isFinite(saved[field])) memory[field] = unit(saved[field]);
      decayMemory(Date.now());
    }
  } catch (_) {}

  function saveMemory() {
    if (!changed) return;
    try {
      decayMemory(Date.now());
      localStorage.setItem(memoryKey, JSON.stringify({ ...memory, at: memoryAt }));
      changed = false;
    } catch (_) {}
  }
  window.addEventListener('pagehide', saveMemory);
  window.setInterval(saveMemory, 8000);

  const responseProfiles = {
    text: { attack: 0.11, release: 0.85,
      tuning: { nucSize: 0.027, mantleBright: 0.16, pktBright: 0.13 }, arousal: 0.25 },
    api: { attack: 0.15, release: 1.65,
      tuning: { cortexSharp: 0.62, fiberFreq: 0.38, bridgeBright: 0.72, pktSharp: 0.43, mantleSharp: 0.24 },
      coherence: 0.26, arousal: 0.18 },
    context: { attack: 0.60, release: 4.65,
      tuning: { mantleR: 0.10, mantleSharp: -0.36, mantleBright: 0.52, nucSize: 0.030, fiberContrast: -2.6 },
      pressure: 0.29, arousal: 0.13 },
    photos: { attack: 0.34, release: 3.65,
      tuning: { featherLen: 0.38, featherTwist: -0.31, dustDens: 0.54, roughness: 0.25, fiberFreq: -0.26 },
      arousal: 0.34, pressure: 0.17 },
    file: { attack: 0.47, release: 3.05,
      tuning: { cortexThick: 0.093, fiberContrast: 4.7, featherLen: 0.15, dustDens: 0.27 },
      pressure: 0.36, arousal: 0.12 },
    laser: { attack: 0.26, release: 3.25,
      tuning: { openArea: 0.18, featherTwist: 0.53, cortexSharp: 0.52, bridgeBright: 0.58, dustDens: -0.29, bloom: 0.065 },
      arousal: 0.40, pressure: 0.36 },
    secret: { attack: 0.27, release: 2.45,
      tuning: { openArea: -0.17, mantleR: -0.063, cortexThick: 0.068, mantleSharp: 0.40, bridgeBright: -0.47, bloom: -0.063 },
      pressure: 0.12, coherence: 0.18 },
    stream: { attack: 0.33, release: 1.85,
      tuning: { featherTwist: 0.30, fiberFreq: 0.26, bridgeBright: 0.28, autoSpin: 0.045, mantleSharp: 0.18 },
      arousal: 0.17, coherence: 0.14 },
    screen: { attack: 0.78, release: 2.25,
      tuning: { featherLen: 0.16, featherTwist: 0.25, openArea: 0.095, mantleR: 0.033,
        bridgeBright: 0.62, peerBright: 0.23, autoSpin: -0.058 },
      coherence: 0.20, pressure: 0.31, arousal: 0.21 },
    preparing: { attack: 0.32, release: 1.25,
      tuning: { fiberContrast: 1.8, cortexThick: 0.023, mantleBright: 0.12 }, pressure: 0.10 },
    transfer: { attack: 0.48, release: 1.55,
      tuning: { bridgeBright: 0.22, fiberContrast: 1.15, cortexThick: 0.018 }, pressure: 0.15 },
    observing: { attack: 0.38, release: 1.25,
      tuning: { bridgeBright: 0.16, peerBright: 0.11 }, arousal: 0.07 },
    probe: { attack: 0.09, release: 0.70,
      tuning: { pktBright: 0.23, pktSharp: 0.31, peerBright: 0.15 }, arousal: 0.14 },
    delay: { attack: 0.45, release: 2.45,
      tuning: { autoSpin: -0.065, fiberContrast: -1.6, mantleSharp: -0.20 }, stress: 0.18 },
    failure: { attack: 0.22, release: 4.25,
      tuning: { cortexThick: 0.062, roughness: 0.23, featherLen: -0.14, redden: 0.11, autoSpin: -0.08 },
      stress: 0.58, pressure: 0.19 },
    declined: { attack: 0.16, release: 1.15,
      tuning: { pktBright: -0.13, bridgeBright: -0.21 }, stress: 0.08 },
    offline: { attack: 1.05, release: 1.80,
      tuning: { openArea: -0.20, cortexThick: 0.102, featherLen: -0.24, dustDens: -0.62, burgundy: 0.22,
        redden: 0.16, mantleR: -0.064, mantleBright: -0.51, bridgeBright: -0.74, autoSpin: -0.16 },
      stress: 0.61, pressure: 0.19 },
    recovery: { attack: 0.53, release: 3.25,
      tuning: { openArea: 0.12, mantleBright: 0.27, peerBright: 0.43, cortexSharp: 0.31, redden: -0.035 },
      coherence: 0.42, arousal: 0.15 },
    dispatch: { attack: 0.13, release: 0.88,
      tuning: { featherTwist: 0.12, bridgeBright: 0.15 }, arousal: 0.07 },
    absorption: { attack: 0.42, release: 1.95,
      tuning: { openArea: 0.054, mantleBright: 0.24 }, pressure: 0.12 }
  };
  // Limits for the combined displacement from the user's saved preset.
  const tuningLimits = {
    openArea: [-0.24, 0.21], cortexThick: [-0.05, 0.13], cortexSharp: [-0.55, 0.86],
    dustDens: [-0.80, 0.72], featherLen: [-0.38, 0.47], featherTwist: [-0.39, 0.67],
    roughness: [-0.12, 0.38], fiberContrast: [-4.6, 6.4], fiberFreq: [-0.42, 0.54], burgundy: [-0.12, 0.30],
    mantleR: [-0.09, 0.11], mantleSharp: [-0.50, 0.58], mantleBright: [-0.64, 0.66],
    nucSize: [-0.04, 0.044], bridgeBright: [-1.10, 0.93], pktBright: [-0.17, 0.34],
    pktSharp: [-0.20, 0.60], peerBright: [-0.10, 0.55], redden: [-0.07, 0.22], bloom: [-0.08, 0.11],
    autoSpin: [-0.19, 0.075]
  };
  const packetKinds = new Set(['text', 'api', 'context', 'photos', 'file', 'laser', 'secret', 'stream']);

  function create(defaults) {
    const baseline = { ...defaults };
    const preset = window.windControlConfig ?? {};
    for (const key of Object.keys(defaults)) {
      const value = preset[key];
      if (typeof value !== typeof defaults[key]) continue;
      if (typeof value === 'number' && !Number.isFinite(value)) continue;
      if (typeof value === 'string' && !/^#[0-9a-f]{6}$/i.test(value)) continue;
      baseline[key] = value;
    }
    Object.freeze(baseline);
    document.documentElement.classList.add('windcontrol-native');
    document.title = 'WindControl · Сеть';

    const reactions = Object.fromEntries(Object.entries(responseProfiles).map(([name, profile]) => [name, {
      ...profile, entries: Object.entries(profile.tuning), energy: 0, level: 0, held: 0
    }]));
    const reactionStates = Object.values(reactions);
    const tuningKeys = Object.keys(tuningLimits);
    const tuning = Object.create(null);
    const shares = new Map();
    const subchannels = new Map();
    const positionKey = 'windcontrol.peer.positions.v1';
    const peerPositions = new Map();
    try {
      for (const [id, point] of Object.entries(JSON.parse(localStorage.getItem(positionKey) ?? '{}'))) {
        if (Number.isFinite(point?.x) && Number.isFinite(point?.y) &&
            point.x >= 0 && point.x <= 1 && point.y >= 0 && point.y <= 1) peerPositions.set(id, point);
      }
    } catch (_) {}
    const visibleLimit = 6;
    let runtime, catalog = [], server, selfId, page = 0, peerUpdate = false, admin = false, portable = false, selectedFiles = 0;
    let personal = false, ownNode = false, consentOnly = false;
    let relayOnline = null;
    let relayPulse = null, relayPulseAt = 0, sharedLoad = 0;
    const hardware = { Cpu: 0, Memory: 0, Gpu: 0 };
    let relayLabel, fileWheel, fileWheelStatus, fileWheelRing, cloudItems;
    let fileWheelMode = '', fileWheelTimer = 0, fileWheelPageTimer = 0, fileWheelFrame = 0, fileWheelDetail = '';
    let fileWheelActions = [], fileWheelScroll = { position: 0, to: 0, max: 0 };
    const fileWheelCells = new Map();
    const packetQueue = [];
    const swarms = new Map();
    let incomingStack, updateCard, updateVersion;
    const incomingCards = new Map();
    let fragment, fragmentWheel;
    let packetAt = 0;
    let graphicsLevel = 0, sampleMs = 16, qualityTime = 0, desktopBusy = false;
    const shardMeasure = document.createElement('canvas').getContext('2d');
    shardMeasure.font = '600 9.5px system-ui, sans-serif';

    function shardLines(name) {
      const fits = text => shardMeasure.measureText(text).width <= 58;
      if (fits(name)) return [name];
      let suffix = name.match(/(?:[\s_-]*\(\d{1,4}\))?(?:\.[\p{L}\d]{1,8})?$/u)?.[0].trim() ?? '';
      if (!fits('…' + suffix)) suffix = name.match(/\.[\p{L}\d]{1,8}$/u)?.[0] ?? '';
      const stem = suffix ? name.slice(0, -suffix.length).trim() : name;
      const words = stem.split(/(?<=[\s_–-])/u);
      let first = '';
      while (words.length && fits(first + words[0])) first += words.shift();
      const rest = words.join('').trim();
      if (first && fits(rest + suffix)) return [first.trim(), rest + suffix].filter(Boolean);
      const letters = Array.from(first ? rest : stem);
      let head = first.trim();
      if (!head) while (letters.length && fits(head + letters[0])) head += letters.shift();
      if (!letters.length && !suffix) return [head];
      let tail = suffix;
      while (letters.length && fits('…' + letters[letters.length - 1] + tail))
        tail = letters.pop() + tail;
      return [head, (letters.length ? '…' : '') + tail].filter(Boolean);
    }
    const graphics = [[1, 1], [0.87, 0.88], [0.74, 0.75], [0.63, 0.65], [0.55, 0.56]];
    const labels = new ResizeObserver(entries => {
      for (const entry of entries) {
        const peer = runtime.peers.find(item => item.el === entry.target);
        if (!peer) continue;
        const size = entry.borderBoxSize[0];
        peer.labelWidth = size.inlineSize;
        peer.labelHeight = size.blockSize;
      }
    });

    function stimulate(name, amount) {
      const state = reactions[name];
      state.energy += (1 - state.energy) * unit(amount);
    }

    function hideFileWheel() {
      window.clearTimeout(fileWheelTimer);
      window.clearTimeout(fileWheelPageTimer);
      fileWheelPageTimer = 0;
      cancelAnimationFrame(fileWheelFrame);
      fileWheelFrame = 0;
      if (!fileWheelMode) return;
      fileWheelMode = '';
      delete fileWheel.dataset.open;
      fileWheel.inert = true;
    }

    const svg = tag => document.createElementNS('http://www.w3.org/2000/svg', tag);
    function petalPaint(prefix) {
      const defs = svg('defs');
      for (const [name, palette] of [['petal', ['#263343', '#151e29', '#10141b']], ['focus', ['#53677b', '#273545', '#18202a']]]) {
        const gradient = svg('radialGradient');
        gradient.id = `${prefix}-${name}`;
        gradient.setAttribute('cy', '42%');
        gradient.setAttribute('r', '72%');
        palette.forEach((color, i) => {
          const stop = svg('stop');
          stop.setAttribute('offset', [0, 0.63, 1][i]);
          stop.setAttribute('stop-color', color);
          stop.setAttribute('stop-opacity', [0.96, 0.77, 0.18][i]);
          gradient.append(stop);
        });
        defs.append(gradient);
      }
      return defs;
    }
    function fileWheelPetals(reset = false) {
      const recipients = [...catalog, ...(server ? [server] : [])].filter(peer => !peer.self && peer.online);
      const next = recipients.map(peer => ({
        title: peer.server && !admin ? 'Личное облако' : peer.name, peer: peer.id,
        run: () => peer.server && !admin ? send(selectedFiles ? 'cloud-staged' : 'cloud-put') :
          send(selectedFiles ? 'send-staged' : 'file', peer.id)
      }));

      if (!reset && next.length === fileWheelActions.length &&
          next.every((item, index) => item.title === fileWheelActions[index].title && item.peer === fileWheelActions[index].peer)) return;
      fileWheelActions = next;
      const capacity = runtime.radialCapacity(next.map(item => item.title), 122, Math.PI * 0.94, 5);
      const max = Math.max(0, next.length - capacity);
      const position = reset ? 0 : Math.min(max, fileWheelScroll.to);
      fileWheelScroll = { capacity, max, from: position, to: position, position, start: 0 };
      fileWheelStatus.textContent = recipients.length ? fileWheelDetail : 'Получатели пока вне сети';
      fileWheelRing.replaceChildren();
      fileWheelCells.clear();
      drawFileWheel(performance.now());
    }

    function moveFileWheel(direction) {
      if (runtime.scrollRadial(fileWheelScroll, direction)) animateFileWheel();
    }

    function animateFileWheel() {
      if (!fileWheelFrame) fileWheelFrame = requestAnimationFrame(drawFileWheel);
    }

    function fileWheelCell(action, key) {
      let cell = fileWheelCells.get(key);
      if (cell) return cell;
      const group = svg('g'), path = svg('path'), text = svg('text');
      group.setAttribute('role', 'button');
      group.setAttribute('tabindex', '0');
      group.setAttribute('aria-label', action.title);
      if (action.peer) group.dataset.peer = action.peer;
      if (action.mark) group.classList.add('radial-scroll-mark');
      group.append(path, text);
      group.addEventListener('click', action.run);
      group.addEventListener('keydown', event => {
        if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); action.run(); }
      });
      group.addEventListener('dragover', event => {
        if (!event.dataTransfer?.types.includes('Files') || (!action.peer && !action.mark)) return;
        event.preventDefault();
        event.dataTransfer.dropEffect = action.peer ? 'copy' : 'none';
        group.dataset.drag = 'yes';
        if (action.dwell && !fileWheelPageTimer)
          fileWheelPageTimer = window.setTimeout(() => { fileWheelPageTimer = 0; action.run(); }, 520);
      });
      group.addEventListener('dragleave', () => {
        delete group.dataset.drag;
        window.clearTimeout(fileWheelPageTimer);
        fileWheelPageTimer = 0;
      });
      fileWheelRing.append(group);
      cell = { group, path, text };
      fileWheelCells.set(key, cell);
      return cell;
    }

    function drawFileWheel(now) {
      fileWheelFrame = 0;
      if (!fileWheelMode) return;
      runtime.updateRadialPosition(fileWheelScroll, now);
      const { count, visible } = runtime.radialViewport(fileWheelActions.length, fileWheelScroll.capacity, fileWheelScroll.position);
      const step = Math.min(1.11, Math.PI * 0.91 / Math.max(1, count));
      const start = Math.PI - count * step / 2;
      const keys = new Set();
      for (const slot of visible) {
        const key = slot.index, action = fileWheelActions[key];
        const { group, path, text } = fileWheelCell(action, key);
        keys.add(key);
        group.style.opacity = Math.min(1, slot.width ** 1.4);
        group.toggleAttribute('data-moving', slot.width < 0.67);
        path.setAttribute('d', runtime.petal(348, 220, 37, 183, start + slot.low * step, start + slot.high * step, 8, 17));
        const mid = start + slot.middle * step, x = 348 + Math.cos(mid) * 112, y = 220 + Math.sin(mid) * 112;
        const fit = Math.max(6, Math.min(20, Math.floor(step * 112 * 0.84 / 6.7)));
        const lines = runtime.radialLabelLines(action.title, fit);
        text.replaceChildren(...lines.map((line, index) => {
          const row = svg('tspan');
          row.setAttribute('x', x);
          row.setAttribute('y', y + (index - (lines.length - 1) / 2) * 13);
          row.textContent = line;
          return row;
        }));
        text.style.opacity = Math.max(0, Math.min(1, (slot.width - 0.49) * 4));
      }

      for (const direction of [-1, 1]) {
        const hidden = direction < 0 ? fileWheelScroll.to : fileWheelScroll.max - fileWheelScroll.to;
        if (!hidden) continue;
        const key = direction < 0 ? 'prior' : 'next';
        const cell = fileWheelCell({ title: direction < 0 ? 'Предыдущие получатели' : 'Следующие получатели',
          mark: true, dwell: true, run: () => moveFileWheel(direction) }, key);
        keys.add(key);
        cell.group.setAttribute('transform', 'translate(301 ' + (direction < 0 ? 363 : 77) + ')');
        cell.path.setAttribute('d', runtime.petal(0, direction < 0 ? -58 : 58, 42, 75,
          (direction < 0 ? 0.5 : -0.5) * Math.PI - 0.46, (direction < 0 ? 0.5 : -0.5) * Math.PI + 0.46, 3, 5));
        cell.text.textContent = direction < 0 ? '‹ ' + hidden : hidden + ' ›';
      }
      for (const [key, cell] of fileWheelCells)
        if (!keys.has(key)) { cell.group.remove(); fileWheelCells.delete(key); }
      if (fileWheelScroll.position !== fileWheelScroll.to) animateFileWheel();
    }

    function showFileWheel(mode, detail) {
      if (!fileWheel) {
        fileWheel = element('aside', '', 'wind-file-wheel');
        fileWheel.dataset.windFileWheel = '';
        fileWheel.setAttribute('aria-label', 'Получатели файлов');
        fileWheelStatus = element('p', '', 'wind-file-status');
        fileWheelStatus.setAttribute('role', 'status');
        const artControls = svg('svg');
        artControls.setAttribute('viewBox', '0 0 360 440');
        artControls.setAttribute('class', 'wind-file-ring');
        fileWheelRing = svg('g');
        artControls.append(petalPaint('wind-file'), fileWheelRing);
        fileWheel.append(fileWheelStatus, artControls);
        document.body.append(fileWheel);
      }
      const changedMode = fileWheelMode !== mode;
      fileWheelMode = mode;
      fileWheel.inert = false;
      fileWheel.dataset.open = '';
      fileWheelDetail = detail;
      if (changedMode) fileWheelPetals(true);
      window.clearTimeout(fileWheelTimer);
    }

    function wheel(event) {
      if (fragment && event.deltaY) {
        event.preventDefault();
        const now = performance.now();
        if (fragment.files.length > 1 && now - fragment.scrolledAt > 65) {
          fragment.index += Math.sign(event.deltaY);
          fragment.scrolledAt = now;
          highlightFragmentTarget();
        }
        return true;
      }
      if (!fileWheelMode || !fileWheelScroll.max) return false;
      const box = fileWheel.getBoundingClientRect();
      if (event.clientX < box.left || event.clientY < box.top || event.clientY > box.bottom) return false;
      if (runtime.wheelRadial(event, fileWheelScroll)) animateFileWheel();
      return true;
    }

    function acceptsFragment(peer) {
      if (!fragment?.files.length || !peer) return false;
      return !peer.server || portable && relayOnline && peer.online;
    }

    function highlightFragmentTarget() {
      for (const peer of runtime.peers) {
        const eligible = acceptsFragment(peer);
        peer.el.toggleAttribute('data-shard-eligible', eligible);
        peer.el.toggleAttribute('data-shard-target', peer === fragment.peer && eligible);
      }
    }

    function makeFragmentWheel() {
      const art = svg('svg'), ring = svg('g');
      art.setAttribute('viewBox', '-144 -144 288 288');
      art.setAttribute('class', 'wind-shard-wheel');
      art.setAttribute('aria-label', 'Недавние файлы');
      art.append(petalPaint('wind-shard'), ring);
      const step = Math.PI / 4;
      const sector = runtime.petal(0, 0, 42, 116, -Math.PI / 2 - step * 0.48, -Math.PI / 2 + step * 0.48, 7, 11);
      const empty = svg('path');
      empty.setAttribute('d', sector);
      empty.setAttribute('transform', 'rotate(180)');
      empty.setAttribute('class', 'shard-empty');
      ring.append(empty);
      const cells = Array.from({ length: 9 }, () => {
        const group = svg('g');
        const path = svg('path'), text = svg('text');
        path.setAttribute('d', sector);
        group.append(path, text);
        ring.append(group);
        return { group, path, text, label: null };
      });
      const status = svg('text');
      status.setAttribute('y', '-129');
      art.append(status);
      document.body.append(art);
      return { art, cells, status };
    }

    function startFragment(x, y) {
      fragmentWheel ??= makeFragmentWheel();
      fragment = { id: String(performance.now()), files: [], phase: 0, index: 0, renderedPhase: NaN, scrolledAt: 0, peer: null };
      fragmentWheel.status.textContent = 'Ищем недавние файлы';
      drawFragment(0);
      moveFragment(x, y, null);
      fragmentWheel.art.setAttribute('data-open', '');
      host.postMessage({ action: 'fragment-context', requestId: fragment.id });
    }

    function positionFragment(x, y) {
      if (!fragment) return;
      const position = `${x.toFixed(1)}px ${y.toFixed(1)}px`;
      if (fragment.position === position) return;
      fragment.position = position;
      fragmentWheel.art.style.left = x.toFixed(1) + 'px';
      fragmentWheel.art.style.top = y.toFixed(1) + 'px';
      const room = Math.min(x, y, innerWidth - x, innerHeight - y);
      fragmentWheel.art.style.setProperty('--shard-wheel-scale', clamp(room / 122, 0.64, 1).toFixed(3));
    }

    function moveFragment(x, y, peer) {
      if (!fragment) return;
      positionFragment(x, y);
      if (peer !== fragment.peer) {
        fragment.peer = peer;
        highlightFragmentTarget();
      }
    }

    function drawFragment(dt) {
      if (!fragment) return;
      const { cells } = fragmentWheel, step = Math.PI / 4;
      fragment.phase += (fragment.index - fragment.phase) * -Math.expm1(-dt * 22);
      if (Math.abs(fragment.index - fragment.phase) < 0.0007) fragment.phase = fragment.index;
      if (fragment.phase === fragment.renderedPhase) return;
      fragment.renderedPhase = fragment.phase;
      const count = fragment.files.length, center = Math.round(fragment.phase);
      cells.forEach((cell, index) => {
        const { group, path, text } = cell;
        const offset = index - 4, item = center + offset;
        const relative = item - fragment.phase;
        const local = count ? (item % count + count) % count : -1;
        const opacity = count && offset >= -Math.floor((count - 1) / 2) && offset <= Math.floor(count / 2)
          ? clamp((3.56 - Math.abs(relative)) * 3, 0, 1) : 0;
        group.style.opacity = opacity;
        group.toggleAttribute('aria-hidden', opacity === 0);
        if (!opacity) return;
        const a = relative * step;
        path.setAttribute('transform', `rotate(${a * 180 / Math.PI})`);
        text.setAttribute('transform', `translate(${79 * Math.sin(a)},${-79 * Math.cos(a)})`);
        const name = fragment.files[local];
        if (cell.label !== name) {
          cell.label = name;
          const lines = shardLines(name);
          text.replaceChildren(...lines.map((line, i) => {
            const row = svg('tspan');
            row.setAttribute('x', '0'); row.setAttribute('y', (i - (lines.length - 1) / 2) * 10);
            row.textContent = line;
            return row;
          }));
        }
        path.toggleAttribute('data-selected', item === fragment.index);
        text.toggleAttribute('data-selected', item === fragment.index);
      });
    }

    function finishFragment(peer) {
      if (!fragment) return false;
      const { id, files, index } = fragment;
      const valid = acceptsFragment(peer);
      for (const device of runtime.peers) {
        device.el.removeAttribute('data-shard-eligible');
        device.el.removeAttribute('data-shard-target');
      }
      fragment = null;
      fragmentWheel.art.removeAttribute('data-open');
      if (!valid) return false;
      host.postMessage({ action: 'fragment-file', requestId: id, peer: peer.id,
        value: String((index % files.length + files.length) % files.length), extra: peer.server ? 'server' : undefined });
      return true;
    }

    function drag(event, direct) {
      if (event.type === 'dragend' || event.type === 'drop') {
        if (fileWheelMode === 'drag') hideFileWheel();
        return;
      }
      if (event.type === 'dragleave') {
        if (fileWheelMode === 'drag' && event.relatedTarget === null) {
          window.clearTimeout(fileWheelTimer);
          fileWheelTimer = window.setTimeout(hideFileWheel, 150);
        }
        return;
      }
      if (!event.dataTransfer?.types.includes('Files')) return;
      if (direct) {
        hideFileWheel();
        return;
      }
      const rightEdge = window.innerWidth - Math.min(290, Math.max(100, window.innerWidth * 0.25));
      if (event.clientX >= rightEdge && fileWheelMode !== 'drag') {
        showFileWheel('drag', 'Перетащите на имя получателя');
        return;
      }
      if (fileWheelMode !== 'drag') return;
      window.clearTimeout(fileWheelTimer);
      if (event.type === 'dragover' && event.clientX < fileWheel.getBoundingClientRect().left - 22)
        fileWheelTimer = window.setTimeout(hideFileWheel, 150);
    }

    function rememberPeerPosition(peer, x, y) {
      peer.position = { x, y };
      peerPositions.set(peer.id, peer.position);
      try { localStorage.setItem(positionKey, JSON.stringify(Object.fromEntries(peerPositions))); } catch (_) {}
    }

    function syncPeers() {
      if (!peerUpdate || runtime.radialOpen() || runtime.movingPeer()) return;
      peerUpdate = false;
      page = Math.min(page, Math.max(0, Math.ceil(catalog.length / visibleLimit) - 1));
      const visible = catalog.slice(page * visibleLimit, (page + 1) * visibleLimit);
      const current = new Map(runtime.peers.map(peer => [peer.id, peer]));

      const next = visible.map(device => {
        let peer = current.get(device.id);
        if (!peer) {
          const el = document.createElement('div');
          const name = document.createElement('span');
          const status = document.createElement('span');
          status.className = 'sub';
          el.className = 'peer-label';
          el.setAttribute('role', 'button');
          el.tabIndex = 0;
          el.append(name, status);
          peer = { id: device.id, el, name, status, x: 0, y: 0, pulse: 0, reach: 0, errPulse: 0,
            armor: device.online ? 0 : 1, position: peerPositions.get(device.id) };
          el.addEventListener('click', () => runtime.openPeer(peer));
          el.addEventListener('keydown', event => {
            if (event.key === 'Enter' || event.key === ' ') {
              event.preventDefault();
              runtime.openPeer(peer);
            }
          });
          runtime.peerLayer.append(el);
          labels.observe(el);
        }
        if (typeof peer.online === 'boolean' && peer.online !== device.online) {
          if (device.online) {
            peer.pulse = 0.82;
            if (relayOnline) stimulate('recovery', 0.27);
          } else {
            peer.errPulse = 0.55;
            if (relayOnline) stimulate('failure', 0.22);
          }
        }
        peer.online = device.online;
        peer.name.textContent = device.name;
        peer.self = device.self === true;
        peer.admin = device.admin === true;
        peer.status.textContent = peer.self ? 'Вы' : !device.online ? 'Вне сети' : peer.admin ? 'Владелец' : 'Доступен';
        current.delete(peer.id);
        return peer;
      });
      current.forEach(peer => { labels.unobserve(peer.el); peer.el.remove(); });
      runtime.peers.splice(0, runtime.peers.length, ...next);
      runtime.layout();
      subchannels.forEach(layoutLane);
    }

    const orbFor = id => runtime.peers.find(peer => peer.id === id);

    function fadeLane(lane) {
      for (const line of lane.lines) line.dur = Math.min(line.dur, line.age + 0.36);
      lane.lines.length = 0;
    }

    function layoutLane(lane) {
      const source = orbFor(lane.from), target = orbFor(lane.to);
      if (source === lane.source && target === lane.target) return;
      lane.source = source;
      lane.target = target;
      fadeLane(lane);
      const leg = (peer, outgoing) => lane.kind === 'laser'
        ? runtime.effect('laser', peer, outgoing, true)
        : runtime.channel(peer, null, lane.kind, outgoing, lane.id, true);
      if (source) lane.lines.push(leg(source, false));
      if (target) lane.lines.push(leg(target, true));
      lane.lines = lane.lines.filter(Boolean);
    }

    function holdLane(kind, from, to, id, phase, duration) {
      const key = [kind, from, to, id].join('/');
      let lane = subchannels.get(key);
      if (phase === 'end') {
        if (lane) {
          lane.until = performance.now() + Math.max(0, 180 - (performance.now() - lane.started));
        }
        return;
      }
      const now = performance.now();
      if (!lane && subchannels.size < 64) {
        lane = { from, to, kind, id, lines: [], started: now };
        subchannels.set(key, lane);
        layoutLane(lane);
      }
      if (lane) lane.until = now + duration;
    }

    function packet(signal, from, to) {
      const kind = packetKinds.has(signal.data) ? signal.data : 'text';
      const size = Math.max(0, Number(signal.size) || 0);
      const file = signal.file || kind === 'file' || kind === 'photos' || kind === 'laser';
      if (kind === 'laser' && signal.kind !== 'observed') return;
      const strength = kind === 'photos' ? 0.34 : kind === 'stream' ? 0.38 :
        file ? 0.62 + 0.24 * unit(Math.log2(1 + size / 4096) / 16) : 0.72;
      stimulate(kind, strength);
      if (file || kind === 'context') {
        stimulate('dispatch', 0.35);
        stimulate('absorption', 0.43);
      }
      if (signal.kind !== 'observed') {
        memory.familiarity = unit(memory.familiarity + 0.015);
        changed = true;
      }
      if (kind === 'laser') {
        holdLane(kind, from, to, signal.lane, 'active', 850);
      } else if (kind === 'stream') {
        holdLane('fragment', from, to, signal.lane, 'active', 900);
      } else if (kind === 'photos' && signal.batch && signal.lane) {
        const key = [from, to, signal.batch].join('/');
        let swarm = swarms.get(key);
        if (!swarm && swarms.size < 64) {
          swarm = { from, to, ids: new Set(), expected: signal.batchCount, until: performance.now() + 620 };
          swarms.set(key, swarm);
        }
        swarm?.ids.add(signal.lane);
      } else {
        const quantity = kind === 'photos' ? Math.min(128, Math.max(1, Math.floor(size))) : 1;
        for (let i = 0; i < quantity && packetQueue.length < 640; i++)
          packetQueue.push({ kind, from, to, id: signal.lane ? signal.lane + '.' + i : from + to + performance.now() });
      }
    }

    function activity(signal) {
      const peer = orbFor(signal.peer);
      const outgoing = signal.kind === 'sent' || signal.kind.startsWith('transfer-out');
      const from = signal.kind === 'observed' || !outgoing ? signal.peer : selfId;
      const to = signal.kind === 'observed' ? signal.target : outgoing ? signal.peer : selfId;
      if (signal.kind === 'observed' || signal.kind.startsWith('transfer-')) {
        if (signal.phase || signal.kind.startsWith('transfer-') || signal.data === 'transfer') {
          const phase = signal.phase ?? (signal.kind.endsWith('-end') ? 'end' : 'active');
          const kind = signal.data;
          if (kind === 'laser' || kind === 'stream')
            holdLane(kind, from, to, signal.lane, phase, kind === 'stream' ? 10500 : 3800);
          if (phase === 'active') stimulate(kind === 'stream' ? 'screen' : kind === 'laser' ? 'laser' : 'transfer', 0.52);
        } else packet(signal, from, to);
        return;
      }
      if (signal.kind === 'screen-ended') {
        const share = shares.get(signal.peer);
        if (share) holdLane('stream', share.from, share.to, 'screen', 'end', 0);
        shares.delete(signal.peer);
        return;
      }
      runtime.wake();
      switch (signal.kind) {
        case 'sent':
        case 'received':
          packet(signal, from, to);
          break;
        case 'queued':
          if (signal.data === 'file' || signal.data === 'laser' || signal.data === 'photos') stimulate('preparing', 0.42);
          if (peer) peer.reach = Math.max(0.55, peer.reach);
          break;
        case 'ping':
        case 'screen-request':
          stimulate('probe', signal.kind === 'ping' ? 0.90 : 0.64);
          if (signal.milliseconds > 250) stimulate('delay', Math.min(0.90, (signal.milliseconds - 200) / 900));
          if (peer) runtime.effect('probe', peer, signal.data === 'viewer');
          break;
        case 'screen-active': {
          stimulate('screen', 0.93);
          const outgoing = signal.data === 'host';
          const share = { from: outgoing ? selfId : signal.peer, to: outgoing ? signal.peer : selfId };
          holdLane('stream', share.from, share.to, 'screen', 'active', Infinity);
          shares.set(signal.peer, share);
          break;
        }
        case 'screen-denied':
          stimulate('declined', 0.85);
          if (peer) peer.errPulse = 0.42;
          break;
        case 'retrying':
        case 'unreachable':
          stimulate('failure', (signal.kind === 'unreachable' ? 0.76 : 0.50) + memory.fatigue * 0.13);
          memory.fatigue = unit(memory.fatigue + 0.055);
          changed = true;
          if (peer) peer.errPulse = 0.9;
          runtime.ripple(0, 0, 1, 0.43, 1, 1.65, 0.15);
          break;
      }
    }

    function incomingNotice(signal) {
      incomingStack ??= document.body.appendChild(element('aside', '', 'wind-incoming'));
      incomingStack.setAttribute('aria-live', 'polite');
      const key = signal.batch ? signal.peer + '/' + signal.batch : signal.messageId;
      const existing = incomingCards.get(key);
      if (existing) {
        existing.count++;
        existing.detail.textContent = `${existing.count} · Входящие файлы`;
        clearTimeout(existing.timer);
        existing.timer = setTimeout(existing.dismiss, 10000);
        return;
      }
      const card = element('button', '', 'wind-incoming-card');
      const portrait = element('canvas', '', 'wind-incoming-orb');
      portrait.width = portrait.height = 88;
      portrait.setAttribute('aria-hidden', 'true');
      const copy = element('span', '', 'wind-incoming-copy');
      const detail = element('span', signal.preview || (signal.file ? 'Входящий файл' : 'Новое сообщение'), 'wind-incoming-detail');
      copy.append(element('strong', signal.title || 'WindControl'), detail);
      card.append(portrait, copy);
      incomingStack.prepend(card);
      const entry = { card, detail, count: 1, timer: 0 };
      incomingCards.set(key, entry);
      runtime.drawPortrait?.(portrait, orbFor(signal.peer));
      function dismiss() {
        if (!incomingCards.has(key)) return;
        clearTimeout(entry.timer);
        incomingCards.delete(key);
        card.setAttribute('data-leaving', '');
        setTimeout(() => card.remove(), 330);
      }
      if (incomingCards.size > 3) {
        const oldest = incomingCards.values().next().value;
        oldest.dismiss();
      }
      entry.dismiss = dismiss;
      entry.timer = setTimeout(dismiss, 10000);
      card.addEventListener('mouseenter', () => clearTimeout(entry.timer));
      card.addEventListener('mouseleave', () => { entry.timer = setTimeout(dismiss, 1600); });
      card.addEventListener('click', () => {
        host.postMessage({ action: signal.file ? 'open-incoming' : 'open-chat-notice', peer: signal.peer, messageId: signal.messageId });
        dismiss();
      });
    }

    function showUpdate(data) {
      updateVersion = data.version;
      updateCard?.remove();
      const panel = element('aside', '', 'wind-update');
      panel.setAttribute('role', 'region');
      panel.setAttribute('aria-label', 'Обновление WindControl');
      const heading = element('div', '', 'wind-update-heading');
      const sphere = element('canvas');
      sphere.width = sphere.height = 88;
      sphere.setAttribute('aria-hidden', 'true');
      const label = element('div');
      label.append(element('h2', 'Обновление WindControl'),
        element('span', 'Версия ' + data.version, 'wind-update-version'));
      heading.append(sphere, label);
      const description = element('p', data.delay ? 'Установится автоматически после текущего обмена.' :
        'Установка начнётся после завершения текущего обмена.');
      description.setAttribute('aria-live', 'polite');
      const actions = element('div', '', 'wind-update-buttons');
      const install = button('Обновить', () => {
        install.disabled = true;
        description.textContent = 'Готово к установке. WindControl откроется снова после обновления.';
        host.postMessage({ action: 'update-install', value: updateVersion });
      }, 'wind-update-primary');
      actions.append(button('Позже', () => {
        panel.remove();
        host.postMessage({ action: 'update-later', value: updateVersion });
      }, 'wind-update-later'), install);
      panel.append(heading, description, actions);
      updateCard = document.body.appendChild(panel);
      runtime.drawPortrait?.(sphere, server);
    }

    function step(cfg, mood, dt) {
      for (const key of tuningKeys) tuning[key] = 0;
      let arousal = 0, pressure = 0, stress = 0, coherence = 0;
      for (const state of reactionStates) {
        if (!state.energy && !state.level && !state.held) continue;
        state.energy *= Math.exp(-dt / state.release);
        if (state.energy < 0.00005) state.energy = 0;
        const target = Math.max(state.held, state.energy);
        const time = target > state.level ? state.attack : Math.min(state.release * 0.48, 0.90);
        state.level += (target - state.level) * -Math.expm1(-dt / time);
        if (target === 0 && state.level < 0.00005) { state.level = 0; continue; }
        const level = state.level;
        for (const [key, amplitude] of state.entries) tuning[key] += amplitude * level;
        arousal += (state.arousal ?? 0) * level;
        pressure += (state.pressure ?? 0) * level;
        stress += (state.stress ?? 0) * level;
        coherence += (state.coherence ?? 0) * level;
      }

      const currentPulse = relayPulse && performance.now() - relayPulseAt < 4300 ? relayPulse : null;
      const targetLoad = currentPulse ? unit(currentPulse.Traffic * 0.55 + currentPulse.LargeFiles * 0.19 + currentPulse.Screens * 0.14) : 0;
      sharedLoad += (targetLoad - sharedLoad) * -Math.expm1(-dt / 0.68);
      arousal += sharedLoad * 0.46;
      pressure += sharedLoad * 0.51;
      tuning.dustDens += sharedLoad * 0.23;
      tuning.featherLen += sharedLoad * 0.14;
      const sample = currentPulse?.Host;
      const fresh = sample && currentPulse.At - sample.At < 8000;
      for (const key of Object.keys(hardware)) {
        const value = fresh && Number.isFinite(sample[key]) ? unit(sample[key]) : 0;
        hardware[key] += (value - hardware[key]) * -Math.expm1(-dt * 0.48);
      }
      tuning.fiberFreq += hardware.Cpu * 0.23;
      tuning.mantleBright += hardware.Cpu * 0.13;
      tuning.cortexThick += hardware.Memory * 0.045;
      tuning.openArea -= hardware.Memory * 0.040;
      tuning.featherTwist += hardware.Gpu * 0.23;
      tuning.bridgeBright += hardware.Gpu * 0.20;
      const rest = unit(1 - (arousal + pressure + stress) * 2) * 0.35;
      tuning.openArea += 0.012 * rest;
      tuning.roughness -= 0.062 * rest;
      for (const key of tuningKeys) {
        const [min, max] = tuningLimits[key];
        cfg[key] = baseline[key] + Math.max(min, Math.min(max, tuning[key]));
      }
      mood.targetArousal = 0.14 + unit(arousal) * 0.62;
      mood.targetPressure = 0.16 + unit(pressure) * 0.64;
      mood.targetCoherence = 0.40 + unit(coherence + 0.12 * rest) * 0.48;
      mood.targetStress = unit(stress) * 0.84;
      return {
        crystal: unit((reactions.api.level * reactions.recovery.level - 0.14) * 1.20),
        shield: unit(reactions.offline.level * 0.96 + Math.max(0, reactions.failure.level - 0.65) * 0.56),
        coherence: unit((coherence - 0.46) * 1.32),
        beat: currentPulse ? ((currentPulse.At + performance.now() - relayPulseAt) % 2600) / 2600 : null
      };
    }

    function attach(value) {
      runtime = value;
      host.addEventListener('message', ({ data }) => {
        if (data.kind === 'incoming') {
          for (const signal of data.items) incomingNotice(signal);
        } else if (data.kind === 'desktop-render') {
          desktopBusy = data.active === true;
        } else if (data.kind === 'network') {
          const firstIdentity = !selfId;
          selfId = data.selfId;
          server = data.devices.find(device => device.server);
          if (data.selfServer && selfId) server = { id: selfId, name: data.self, online: true, server: true, self: true };
          catalog = data.devices.filter(device => !device.server);
          if (selfId && !data.selfServer) catalog.push({ id: selfId, name: data.self, online: true, self: true });
          catalog.sort((a, b) => a.id.localeCompare(b.id));
          if (firstIdentity && selfId) page = Math.max(0, Math.floor(catalog.findIndex(device => device.self) / visibleLimit));
          relayLabel ??= document.body.appendChild(element('div', '', 'wind-relay-label'));
          relayLabel.textContent = (server?.name || 'Узел обмена') + (data.portable && data.online === false ? ' · вне сети' : '');
          if (fileWheelMode === 'drag') fileWheelPetals();
          admin = data.admin === true;
          portable = data.portable === true;
          personal = data.personal === true;
          ownNode = data.ownNode === true;
          consentOnly = data.consentOnly === true;
          const connected = data.online !== false;
          if (connected !== relayOnline) {
            if (relayOnline === false && connected) stimulate('recovery', 0.95);
            reactions.offline.held = connected ? 0 : 1;
            relayOnline = connected;
          }
          runtime.status(!connected && data.devices.length === 0 ? (data.status || '') : '');
          peerUpdate = true;
          syncPeers();
        } else if (data.kind === 'cloud-list') {
          const entries = data.entries ?? [];
          const prefix = data.folder ? data.folder + '/' : '';
          const folders = (data.folders ?? []).map(name => action(name, 'Папка', 'cloud-folder', prefix + name));
          if (data.moreFolders) folders.push(action('Ещё папки', '', 'cloud-more-folders'));
          const files = entries.map(file => ({
            label: file.Name, sub: bytesLabel(file.Size), children: [
              action('Скачать', '', 'cloud-get', file.Id),
              ...(!data.shared || file.CanDelete ? [{ label: 'Удалить', sub: '', danger: true, children: [
                { ...action('Удалить файл', file.Name, 'cloud-delete', file.Id), danger: true }
              ] }] : [])
            ]
          }));
          const content = [...folders, ...files];
          const makePage = offset => {
            const items = content.slice(offset, offset + 5);
            if (offset + 5 < content.length)
              items.push({ label: 'Дальше', sub: '', children: () => makePage(offset + 5) });
            else if (data.more) items.push(action('Дальше', 'Следующие файлы', 'cloud-more'));
            if (!offset) {
              const parent = data.folder?.split('/').slice(0, -1).join('/') ?? '';
              items.push({ label: data.folder?.split('/').at(-1) || data.scope || 'Облако',
                sub: bytesLabel(data.used) + ' / ' + bytesLabel(data.limit), children: [
                  action('Загрузить', 'Файлы', 'cloud-put'),
                  ...(data.folders ? [action('Загрузить папку', '', 'cloud-put-folder')] : []),
                  ...(data.folder ? [action('Вверх', '', 'cloud-folder', parent), action('Скачать папку', '', 'cloud-get-folder')] : [])
                ] });
            }
            return items;
          };
          cloudItems = makePage(0);
          runtime.closeRadial();
          runtime.openCore();
        } else if (data.kind === 'relay-pulse') {
          relayPulse = data.pulse;
          relayPulseAt = performance.now();
        } else if (data.kind === 'selection') {
          selectedFiles = data.count;
        } else if (data.kind === 'fragment-context') {
          if (fragment?.id !== data.id) return;
          fragment.files = data.files ?? [];
          fragmentWheel.status.textContent = fragment.files.length ? '' : 'Недавних файлов пока нет';
          fragment.renderedPhase = NaN;
          highlightFragmentTarget();
        } else if (data.kind === 'activity') data.events.forEach(activity);
        else if (data.kind === 'notice') runtime.whisper(data.text);
        else if (data.kind === 'dialog') {
          runtime.closeRadial();
          const peer = catalog.find(device => device.id === data.peerId) ?? (server?.id === data.peerId ? server : null) ??
            (data.peerId ? { id: data.peerId, online: data.peerOnline } : null);
          showDialog(data, canvas => runtime.drawPortrait?.(canvas, peer));
        }
        else if (data.kind === 'chat-close' && sheet?.classList.contains('chat')) closeDialog();
        else if (data.kind === 'chat-history' && historyView?.id === data.id) historyView.render(data.history);
        else if (data.kind === 'outbox-history' && historyView?.id === data.id) historyView.render(data.history, data);
        else if (data.kind === 'update-ready' && data.version) showUpdate(data);
        else if (data.kind === 'focus-peer' || data.kind === 'reveal-peer') {
          if (server?.id === data.peer && !server.self) { runtime.openCore(); return; }
          const index = catalog.findIndex(device => device.id === data.peer);
          if (index < 0) return;
          page = Math.floor(index / visibleLimit);
          runtime.closeRadial();
          peerUpdate = true;
          syncPeers();
          const peer = runtime.peers.find(device => device.id === data.peer);
          if (peer && data.kind === 'focus-peer') runtime.openPeer(peer);
          else if (peer) peer.pulse = 0.62;
        }
      });
      window.addEventListener('keydown', event => {
        if (event.key !== 'Escape') return;
        if (fragment) finishFragment(null);
        hideFileWheel();
        if (sheet?.open) sheet.oncancel?.(event);
        runtime.closeRadial();
      });
    }

    function frame(cfg, number, elapsed) {
      if (failed) return;
      drawFragment(elapsed);
      if (number === 1) send('ready');
      syncPeers();
      const now = performance.now();
      let screens = 0, lasers = 0, transfers = 0;
      subchannels.forEach((lane, key) => {
        if (now >= lane.until) {
          fadeLane(lane);
          subchannels.delete(key);
        } else if (lane.kind === 'stream') screens++;
        else if (lane.kind === 'laser') lasers++;
        else if (lane.kind === 'transfer') transfers++;
      });
      reactions.screen.held = unit(screens * 0.47);
      reactions.laser.held = unit(lasers * 0.45);
      reactions.transfer.held = unit(transfers * 0.21);
      swarms.forEach((swarm, key) => {
        if (now < swarm.until && swarm.ids.size < swarm.expected) return;
        const source = orbFor(swarm.from), target = orbFor(swarm.to);
        let index = 0;
        for (const id of swarm.ids) {
          runtime.route('photos', source, target, id, (index * 0.61803398875 % 1) * 0.13, (index + 0.5) / swarm.ids.size - 0.5);
          index++;
        }
        swarms.delete(key);
      });
      if (packetQueue.length && now >= packetAt) {
        packetAt = now + (packetQueue.length > 24 ? 18 : 42);
        for (const packet of packetQueue.splice(0, packetQueue.length > 48 ? 3 : 1))
          runtime.route(packet.kind, orbFor(packet.from), orbFor(packet.to), packet.id);
      }
      if (!desktopBusy && elapsed < 0.16 && !document.hidden) {
        sampleMs += (elapsed * 1000 - sampleMs) * 0.07;
        qualityTime += elapsed;
      }
      if (qualityTime < 1.5) return;
      qualityTime = 0;
      decayMemory(Date.now());
      const next = sampleMs > 28 ? Math.min(graphics.length - 1, graphicsLevel + 1)
        : sampleMs < 14.5 ? Math.max(0, graphicsLevel - 1) : graphicsLevel;
      if (next === graphicsLevel) return;
      graphicsLevel = next;
      cfg.resScale = baseline.resScale * graphics[next][0];
      cfg.raySteps = Math.max(24, Math.round(baseline.raySteps * graphics[next][1]));
      runtime.resize();
    }

    const action = (label, sub, command, peer) => ({ label, sub, action: () => send(command, peer) });
    const bytesLabel = bytes => bytes >= 1024 ** 3 ? (bytes / (1024 ** 3)).toFixed(1) + ' ГБ' :
      bytes >= 1024 ** 2 ? Math.round(bytes / (1024 ** 2)) + ' МБ' : Math.ceil(bytes / 1024) + ' КБ';
    const cloud = () => ({ label: 'Облако', sub: '', children: [
      action('Мои файлы', 'Личное', 'cloud-list'), action('Общее', 'Файлы участников', 'cloud-room-list'),
      action('Загрузить', 'С компьютера', 'cloud-personal-put'),
      action('Загрузить папку', '', 'cloud-personal-folder'),
      ...(selectedFiles ? [action('Выбранные', selectedFiles + ' файлов', 'cloud-staged')] : [])
    ] });
    function menu(peer) {
      if (peer?.self) return [action('Моё имя', 'Изменить', 'rename-self'), action('Входящие', 'Открыть папку', 'inbox'),
        action('Очередь', 'Исходящие', 'outbox'), action('Мои сервисы', 'Публикации', 'local-services'),
        action('Подключить сервис', 'Инструкция агенту', 'service-guide'),
        ...(updateVersion ? [action('Обновить', 'Версия ' + updateVersion, 'show-update')] : [])];
      if (!peer) {
        if (cloudItems) { const result = cloudItems; cloudItems = null; return result; }
        const items = [action('Устройства', '', 'devices'), action('Сервисы', 'Сеть', 'discover-services')];
        if (personal) items.push(action('Мои сети', '', 'open-networks'));
        if (portable) items.unshift(cloud());
        if (admin && server && !server.self) items.push({ label: 'Сервер', sub: '', children: menu(server) });
        if (admin) items.push({ label: 'Сеть', sub: '', children: [
          action('Комната', 'Создать', 'admin-room'), action('Заявки', 'Одобрить', 'admin-approve'),
          action('Участники', 'Распределить', 'admin-members'),
          action('Внешний API', 'HTTPS-доступ', 'public-api-settings'),
          ...(ownNode ? [action('Пригласить', 'Разовый код', 'own-invite'),
            action('Адрес узла', 'Настроить', 'own-address'), action('Отозвать коды', '', 'own-revoke-invites')] :
            [action('Обновления', 'Запросить', 'admin-refresh')])
        ] });
        if (!portable) items.push(action('Входящие', 'Открыть папку', 'inbox'));
        if (selectedFiles) {
          items.unshift({ label: 'Файлы', sub: selectedFiles + ' выбрано', children: [
            action('Отправить', 'Выбрать получателя', 'choose-staged'),
            action('Очистить', 'Снять выбор', 'clear-files')
          ] });
        }
        return items;
      }
      if (peer.server && !admin) return personal && peer.admin ?
        [...cloud().children, action('Сообщения', '', 'chat', peer.id), action('Сервисы', '', 'services', peer.id)] : cloud().children;
      if (!peer.online && !peer.server) {
        const items = [action('Сообщения', 'История', 'chat', peer.id), { label: 'Вне сети', sub: '' }];
        if (admin) items.push({ label: 'Устройство', sub: '', children: [
          action('Имя', 'Изменить', 'admin-rename', peer.id), action('Комната', 'Переместить', 'admin-move', peer.id),
          action('Отозвать', 'Доступ', 'admin-revoke', peer.id)
        ] });
        return items;
      }
      const files = selectedFiles ? {
        label: 'Файлы', sub: selectedFiles + ' выбрано', children: [
          action('Отправить', 'Выбранные файлы', 'send-staged', peer.id), action('Выбрать', 'Другие файлы', 'file', peer.id)
        ]
      } : action('Файлы', '', 'file', peer.id);
      if (peer.admin && !admin) return [files, action('Сообщения', '', 'chat', peer.id), action('Сервисы', '', 'services', peer.id)];
      const items = [action('Сообщения', '', 'chat', peer.id), files];
      if (peer.online) {
        items.push(action('Сервисы', 'Открыть', 'services', peer.id));
        const screens = [action('Управлять', 'С подтверждением', 'desktop', peer.id), action('Просмотр', 'Только видео', 'screen', peer.id)];
        if (admin && !consentOnly) screens.push(action('Без запроса', 'При наличии доступа', 'desktop-unattended', peer.id));
        items.unshift({ label: 'Управление', sub: 'Удалённый экран', children: screens });
      }
      if (admin) items.push({ label: peer.server ? 'Параметры' : 'Устройство', sub: '', children: [
        action(peer.server ? 'Имя сервера' : 'Имя', 'Изменить', 'admin-rename', peer.id),
        ...(peer.online ? [action('Связь', 'Проверить', 'ping', peer.id)] : []),
        ...(peer.server ? (consentOnly ? [] : [action('Доступ', 'Без запроса', 'admin-server-control')]) :
          [action('Комната', 'Переместить', 'admin-move', peer.id), action('Отозвать', 'Доступ', 'admin-revoke', peer.id)])
      ] });
      return items;
    }

    function drop(files, peer, event) {
      const choice = peer ? null : event?.target.closest?.('[data-wind-file-wheel] [data-peer]');
      if (fileWheelMode === 'drag') hideFileWheel();
      if (choice?.hasAttribute('data-moving')) return;
      if (!peer && !choice && event?.target.closest?.('[data-wind-file-wheel] [role=button]')) return;
      if (choice) {
        const id = choice.dataset.peer;
        peer = (server?.id === id ? server : catalog.find(device => device.id === id));
        if (!peer?.online) return;
        delete choice.dataset.drag;
        hideFileWheel();
      }
      if (peer?.self) peer = null;
      if (peer && !peer.online) {
        runtime.whisper('Устройство вне сети');
        hideFileWheel();
        return;
      }
      const selection = Array.from(files).slice(0, 128);
      const operation = peer?.server && !admin ? 'cloud-drop' : peer ? 'dropped-file' : 'stage-files';
      if (host.postMessageWithAdditionalObjects) host.postMessageWithAdditionalObjects(
        { action: operation, peer: peer?.id ?? null }, selection);
      else if (peer) send('file', peer.id);
    }

    return { baseline, attach, step, frame, menu, wheel, drag, drop, showFailure, startFragment, moveFragment, positionFragment,
      rememberPeerPosition,
      desktopBusy: () => desktopBusy,
      finishFragment, acceptsFragment, serverPeer: () => server };
  }

  window.windControl = Object.freeze({ create });
})();
