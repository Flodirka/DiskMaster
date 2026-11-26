import React, { useEffect, useRef, useState } from 'react';
import { ArrowRight, ArrowUp, Bot, Check, ChevronDown, History, MessageSquare, Paperclip, Plug, Plus, Server, Square, SquareTerminal, X } from 'lucide-react';
import { useLocale } from './locale.jsx';

const { Button, Card, IconButton } = window.AGDV;
const host = window.chrome?.webview;
const emptyEndpoint = { baseUrl: 'http://127.0.0.1:11434/v1', model: '', apiKey: '' };

function MessageText({ text }) {
  const inline = value => value.split(/(\*\*[^*\n]+\*\*|`[^`\n]+`)/g).map((part, index) =>
    part.startsWith('**') && part.endsWith('**') ? <strong key={index}>{part.slice(2, -2)}</strong>
      : part.startsWith('`') && part.endsWith('`') ? <code key={index}>{part.slice(1, -1)}</code> : part);
  const blocks = text.split(/\n\s*\n/);
  return <div className="agent-reply-text">{blocks.map((block, index) => {
    const lines = block.split('\n');
    if (lines.every(line => /^\s*[-*] /.test(line))) return <ul key={index}>{lines.map((line, i) => <li key={i}>{inline(line.replace(/^\s*[-*] /, ''))}</li>)}</ul>;
    if (lines.every(line => /^\s*\d+[.)] /.test(line))) return <ol key={index}>{lines.map((line, i) => <li key={i}>{inline(line.replace(/^\s*\d+[.)] /, ''))}</li>)}</ol>;
    return <p key={index}>{inline(block.replace(/^#{1,6} /, ''))}</p>;
  })}</div>;
}

export default function AgentChat({ open, close, openSettings, send, origin, project, folder, request, review, selection, setSelection }) {
  const { tr, date } = useLocale();
  const [models, setModels] = useState(null);
  const [apiModel, setApiModel] = useState(null);
  const [modelOpen, setModelOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [status, setStatus] = useState('');
  const [error, setError] = useState('');
  const [turns, setTurns] = useState([]);
  const [text, setText] = useState('');
  const [draft, setDraft] = useState(null);
  const [saved, setSaved] = useState(null);
  const [section, setSection] = useState('chat');
  const [past, setPast] = useState(null);
  const [pendingRequest, setPendingRequest] = useState(null);
  const [attached, setAttached] = useState(null);
  const [width, setWidth] = useState(410);
  const dock = useRef(null);
  const drag = useRef(null);
  const transcript = useRef(null);
  const composer = useRef(null);
  const seenRequest = useRef(null);
  const inFlight = useRef(false);
  const requestedModels = useRef(false);
  const groups = [...(models ?? []), ...(apiModel ? [{ provider: 'api', name: 'OpenAI-compatible', models: [{ id: apiModel, name: apiModel }] }] : [])];
  const selectedGroup = groups.find(group => group.provider === selection?.provider);
  const selected = selectedGroup?.models.find(item => item.id === selection?.model);
  const toolLabels = {
    diskmaster_health: tr('Reading storage totals', 'Читаем сведения о хранилищах'),
    diskmaster_find_files: tr('Searching the index', 'Ищем в индексе'),
    diskmaster_browse: tr('Opening a folder index', 'Открываем индекс папки'),
    diskmaster_analyze: tr('Analyzing the full indexed scope', 'Анализируем полную область индекса'),
    diskmaster_findings: tr('Checking cleanup evidence', 'Проверяем данные для очистки'),
    diskmaster_save_draft: tr('Validating the plan', 'Проверяем план')
  };

  useEffect(() => {
    const receive = ({ data }) => {
      switch (data.type) {
        case 'agentChatModels':
          setModels(data.groups);
          setApiModel(data.apiModel);
          break;
        case 'agentConnectionStatus':
          if (data.disconnected || data.model) setApiModel(data.model ?? null);
          break;
        case 'agentChatStatus':
          setBusy(data.busy);
          if (!data.busy) inFlight.current = false;
          if (data.busy) setError('');
          setStatus(data.busy ? tr('Working…', 'Агент работает…') : '');
          break;
        case 'agentChatText':
          setTurns(old => old.map(turn => {
            if (turn.id !== data.turnId) return turn;
            const replies = turn.replies ?? [];
            const found = replies.some(reply => reply.messageId === data.messageId);
            return { ...turn, replies: found ? replies.map(reply => reply.messageId === data.messageId
              ? { ...reply, text: reply.text + data.text } : reply) : [...replies, { messageId: data.messageId, text: data.text }] };
          }));
          break;
        case 'agentChatTool':
          setStatus(toolLabels[data.tool] ?? tr('Reading catalog data', 'Читаем данные каталога'));
          break;
        case 'agentChatError':
        case 'agentChatNotice':
          setError(data.text);
          break;
        case 'agentChatDraft':
          setDraft(data.id);
          break;
        case 'agentChatSaved':
          setSaved(data.id);
          break;
        case 'agentChatHistory':
          setPast(data);
          break;
        case 'agentChatOpened': {
          setSelection({ provider: data.provider ?? 'api', model: data.model });
          setTurns(data.turns);
          setDraft(data.draftId);
          setSaved(data.id);
          setError('');
          setSection('chat');
          break;
        }
      }
    };
    host?.addEventListener('message', receive);
    return () => host?.removeEventListener('message', receive);
  }, [tr]);

  useEffect(() => {
    if (open && !requestedModels.current) {
      requestedModels.current = true;
      send('agentChatModels');
    }
  }, [open, send]);

  useEffect(() => {
    if (!request || seenRequest.current === request) return;
    seenRequest.current = request;
    setText(request.text);
    setPendingRequest(request);
    setSection('chat');
    if (!busy) setModelOpen(true);
  }, [request]);

  useEffect(() => {
    if (!open || busy) setModelOpen(false);
  }, [open, busy]);

  useEffect(() => {
    if (!modelOpen) return;
    const dismiss = event => {
      if (!dock.current?.querySelector('.agent-pick')?.contains(event.target)) setModelOpen(false);
    };
    document.addEventListener('pointerdown', dismiss);
    return () => document.removeEventListener('pointerdown', dismiss);
  }, [modelOpen]);

  const submit = (turn) => {
    if (!turn.text || busy || inFlight.current || !selected) return false;
    inFlight.current = true;
    setModelOpen(false);
    const turnId = crypto.randomUUID();
    setTurns(old => [...old, { id: turnId, user: turn.text, reply: '', replies: [] }]);
    send('agentChatSend', { provider: selection.provider, model: selected.id, ...turn, turnId });
    return true;
  };

  useEffect(() => {
    if (open && section === 'chat') composer.current?.focus();
  }, [open, section]);
  useEffect(() => { transcript.current?.scrollTo(0, transcript.current.scrollHeight); }, [turns, draft, open, section]);

  const reset = (preserveDraft = false) => {
    send('agentChatReset');
    setTurns([]);
    setDraft(null);
    setSaved(null);
    if (!preserveDraft) {
      setText('');
      setAttached(null);
      setPendingRequest(null);
    }
    setError('');
    composer.current?.focus();
  };
  const chooseModel = (provider, model) => {
    if ((saved || turns.length) && (selection?.provider !== provider || selection.model !== model)) reset(true);
    const choice = { provider, model };
    setSelection(choice);
    localStorage.setItem('diskmaster-chat-model', JSON.stringify(choice));
    setModelOpen(false);
    composer.current?.focus();
  };
  const sendMessage = () => {
    const message = text.trim();
    if (!message) return;
    const prompt = attached
      ? message + '\n\n' + tr('Indexed folder', 'Папка в индексе') + ' (' + attached.source + ') ' + attached.path
      : message;
    if (submit({ text: prompt, mode: pendingRequest?.mode ?? null,
      project: pendingRequest?.project ?? project?.id ?? null, origin: pendingRequest?.origin ?? origin })) {
      setText('');
      setAttached(null);
      setPendingRequest(null);
    }
  };
  const resize = next => setWidth(Math.min(760, Math.max(320, next)));
  return <aside id="agent-chat-dock" ref={dock} hidden={!open} className="agent-dock" style={{ '--agent-dock-width': width + 'px' }}
    aria-label={tr('Agent chat', 'Чат с агентом')} onKeyDown={event => {
      if (event.key === 'Escape' && !event.defaultPrevented) {
        event.preventDefault();
        if (modelOpen) setModelOpen(false);
        else close();
      }
    }}>
    <div className="agent-resizer" role="separator" aria-orientation="vertical" tabIndex={0}
      aria-label={tr('Resize chat', 'Изменить ширину чата')} aria-valuemin={320} aria-valuemax={760} aria-valuenow={width}
      onPointerDown={event => {
        drag.current = { x: event.clientX, width: dock.current.offsetWidth };
        event.currentTarget.setPointerCapture(event.pointerId);
      }}
      onPointerMove={event => { if (drag.current) resize(drag.current.width + drag.current.x - event.clientX); }}
      onLostPointerCapture={() => { drag.current = null; }}
      onKeyDown={event => {
        if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') return;
        event.preventDefault();
        resize(width + (event.key === 'ArrowLeft' ? 24 : -24));
      }} />
    <div className="agent-dock-body">
      <header className="agent-panel-head">
        <div className="agent-sections" role="group" aria-label={tr('Chat sections', 'Разделы чата')}>
          <button type="button" className="agent-section" aria-pressed={section === 'chat'} onClick={() => setSection('chat')}>
            <MessageSquare size={14} aria-hidden="true" />{tr('Chat', 'Чат')}</button>
          <button type="button" className="agent-section" aria-pressed={section === 'history'} onClick={() => {
            setSection('history');
            send('agentChatHistory', { offset: 0 });
          }}><History size={14} aria-hidden="true" />{tr('History', 'История')}</button>
        </div>
        <IconButton label={tr('New chat', 'Новый чат')} variant="ghost" disabled={busy} onClick={() => { setSection('chat'); reset(); }}>
          <Plus size={16} aria-hidden="true" />
        </IconButton>
        <IconButton label={tr('Close chat', 'Закрыть чат')} variant="ghost" onClick={close}><X size={16} aria-hidden="true" /></IconButton>
      </header>
      <section className="agent-section-body" hidden={section !== 'chat'} aria-label={tr('Chat', 'Чат')}>
        {turns.length === 0 && <div className="agent-start">
          <Bot size={23} aria-hidden="true" />
          <h3>{tr('Ask about your indexed files', 'Спросите о файлах в индексе')}</h3>
          <p>{tr('Find files, understand storage usage, or plan changes.',
            'Найдите файлы, изучите хранилище или запланируйте изменения.')}</p>
          {models && !groups.some(group => group.models.length) && <Button variant="ghost" size="sm" onClick={openSettings}>
            <Plug size={15} aria-hidden="true" />{tr('Connect an agent', 'Подключить агента')}
          </Button>}
        </div>}
        <div className="agent-messages" ref={transcript} role="log" aria-label={tr('Conversation', 'Разговор')} aria-live="off">
          {turns.map((turn, index) => <div className="agent-turn" key={index}>
            <p className="agent-owner">{turn.user}</p>
            {(turn.replies ?? (turn.reply ? [{ messageId: 'legacy', text: turn.reply }] : [])).map(reply => <div className="agent-reply" key={reply.messageId}>
              {selected && <small>{selected.name}</small>}<MessageText text={reply.text} />
            </div>)}
          </div>)}
          {draft && <Button variant="outline" size="sm" onClick={() => review(draft)}>
            {tr('Open plan', 'Открыть план')} #{draft}<ArrowRight size={14} aria-hidden="true" />
          </Button>}
        </div>
        {error && <p className="agent-alert" role="alert">{error}</p>}
        {status && <p className="agent-alert muted" role="status">{status}</p>}
        <form className="agent-composer" onSubmit={event => { event.preventDefault(); sendMessage(); }}>
          {attached && <button type="button" className="agent-chip" onClick={() => setAttached(null)}>
            <span title={attached.path}>{attached.path}</span><X size={13} aria-label={tr('Remove attachment', 'Убрать вложение')} />
          </button>}
          <textarea ref={composer} aria-label={tr('Message the agent', 'Сообщение агенту')} placeholder={tr('Message the agent…', 'Сообщение агенту…')} rows="2"
            value={text} onChange={event => setText(event.target.value)} onKeyDown={event => {
              if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) {
                event.preventDefault();
                sendMessage();
              }
            }} />
          <div className="agent-composer-bar">
            <IconButton label={tr('Attach current indexed folder', 'Приложить текущую папку из индекса')}
              variant="ghost" disabled={!folder || busy} onClick={() => setAttached(folder)}><Paperclip size={16} aria-hidden="true" /></IconButton>
            <div className="agent-pick" onKeyDown={event => {
              if (event.key === 'Escape' && modelOpen) {
                event.preventDefault();
                setModelOpen(false);
                event.currentTarget.querySelector('.agent-model-trigger').focus();
              }
            }}>
              <Button variant="ghost" className="agent-model-trigger" aria-expanded={modelOpen} aria-controls="agent-model-menu"
                onClick={() => setModelOpen(value => !value)} disabled={busy}>
                <span>{selected ? selected.name : tr('Choose model', 'Выбрать модель')}</span><ChevronDown size={14} aria-hidden="true" />
              </Button>
              <Card id="agent-model-menu" className="agent-model-menu" padding="var(--space-2)" hidden={!modelOpen}
                role="group" aria-label={tr('Available models', 'Доступные модели')}>
                {!models && <p className="agent-sub">{tr('Finding installed agents…', 'Ищем установленных агентов…')}</p>}
                {groups.map(group => <div className="agent-model-group" key={group.provider}>
                  <p className="agent-model-group-name">{group.name}{group.version && ' ' + group.version}</p>
                  {group.error && <p className="agent-sub">{group.error}</p>}
                  {group.models.map(item => {
                    const active = selection?.provider === group.provider && selection?.model === item.id;
                    return <Button variant="ghost" size="sm" key={item.id} className="agent-model-option" aria-pressed={active} disabled={busy}
                      onClick={() => chooseModel(group.provider, item.id)}>
                      <span>{item.name}</span>{active && <Check size={15} aria-hidden="true" />}
                    </Button>;
                  })}
                </div>)}
              </Card>
            </div>
            <span className="agent-bar-gap" />
            {busy ? <IconButton label={tr('Stop', 'Остановить')} variant="outline" onClick={() => send('agentChatCancel')}><Square size={15} /></IconButton>
              : <Button className="agent-send" type="submit" aria-label={tr('Send message', 'Отправить сообщение')} disabled={!selected || !text.trim()}>
                <ArrowUp size={16} aria-hidden="true" />
              </Button>}
          </div>
        </form>
      </section>
      <section className="agent-section-body agent-history" hidden={section !== 'history'} aria-label={tr('Chat history', 'История чатов')}>
        <div className="agent-chats">
          {past?.entries.map(item => <button type="button" className="agent-chat" aria-current={item.id === saved ? 'true' : undefined}
            key={item.id} disabled={busy} onClick={() => send('agentChatOpen', { id: item.id })}>
            <span className="agent-chat-name">{item.title}</span>
            <span className="agent-sub">{item.status} · {date(item.created, { dateStyle: 'short', timeStyle: 'short' })}</span>
          </button>)}
          {past?.entries.length === 0 && <p className="agent-sub">{tr('No saved chats yet.', 'Сохранённых чатов пока нет.')}</p>}
          {error && <p className="agent-alert" role="alert">{error}</p>}
        </div>
        {past && (past.offset > 0 || past.more) && <div className="actions">
          <Button size="sm" variant="outline" disabled={past.offset === 0}
            onClick={() => send('agentChatHistory', { offset: past.offset - 30 })}>{tr('Previous', 'Назад')}</Button>
          <Button size="sm" variant="outline" disabled={!past.more}
            onClick={() => send('agentChatHistory', { offset: past.offset + 30 })}>{tr('Next', 'Далее')}</Button>
        </div>}
      </section>
    </div>
  </aside>;
}

export function AgentProviderSettings({ send, selection, native = {}, status, apiConnected, clearNative }) {
  const { tr } = useLocale();
  const [endpoint, setEndpoint] = useState(emptyEndpoint);
  const [apiExpanded, setApiExpanded] = useState(false);
  const edit = (field, value) => setEndpoint(old => ({ ...old, ...(field === 'baseUrl' ? { apiKey: '' } : {}), [field]: value }));
  const state = (connected, checking, failed = false) => <span className={'provider-state' + (connected && !checking ? ' online' : '')} role="status">
    <i aria-hidden="true" />{checking ? tr('Checking…', 'Проверяем…') : connected ? tr('Connected', 'Подключён')
      : failed ? tr('Check failed', 'Проверка не пройдена') : tr('Not checked', 'Не проверен')}
  </span>;
  return <div className="provider-list">
    {[['codex', 'Codex'], ['claude', 'Claude Code']].map(([provider, name]) => {
      const model = selection?.provider === provider ? selection.model : null;
      const check = native[provider];
      const result = check?.result;
      const detail = result?.error || (result?.signedIn === false ? tr('Sign in to the CLI', 'Войдите в CLI')
        : result?.modelAvailable === false && check.model === model ? tr('Model missing from the list', 'Модели нет в списке') : '');
      const connected = !!result?.signedIn && !detail;
      const label = connected ? tr('Clear connection check', 'Сбросить проверку подключения')
        : tr('Check connection', 'Проверить подключение');
      return <div className="provider-row" key={provider}>
        <span className="provider-icon"><SquareTerminal size={16} aria-hidden="true" /></span>
        <div className="provider-text">
          <strong>{name}</strong>
          <small title={result?.version}>{tr('Local CLI', 'Локальный CLI')}</small>
          {detail && <small role="alert">{detail}</small>}
          {result?.signedIn === false && <Button className="provider-recovery" variant="ghost" size="sm"
            onClick={() => send('agentChatOpenDesktop', { provider })}>{tr('Open desktop app', 'Открыть приложение')}</Button>}
        </div>
        {state(connected, check?.busy, !!detail)}
        <IconButton label={name + ' · ' + label} variant="ghost" disabled={check?.busy}
          onClick={() => connected ? clearNative(provider) : send('agentChatCheckNative', { provider, model })}>
          {connected ? <X size={16} aria-hidden="true" /> : <Plug size={16} aria-hidden="true" />}
        </IconButton>
      </div>;
    })}
    <div className="api-provider">
      <div className="provider-row">
        <span className="provider-icon"><Server size={16} aria-hidden="true" /></span>
        <div className="provider-text"><strong>{tr('OpenAI-compatible API', 'OpenAI-совместимый API')}</strong>
          <small>{tr('Local or remote endpoint', 'Локальный или удалённый сервер')}</small></div>
        {state(apiConnected, status?.busy, !!status?.error)}
        {apiConnected && <IconButton label={tr('Disconnect', 'Отключить')} variant="ghost" disabled={status?.busy}
          onClick={() => send('agentChatDisconnectApi')}><X size={16} aria-hidden="true" /></IconButton>}
        <IconButton label={tr('Configure endpoint', 'Настроить сервер')} variant="ghost" aria-controls="agent-api-form"
          aria-expanded={apiExpanded} onClick={() => setApiExpanded(value => !value)}><ChevronDown size={16} aria-hidden="true" /></IconButton>
      </div>
      <form className="api-settings-form" id="agent-api-form" hidden={!apiExpanded}
        onSubmit={event => { event.preventDefault(); send('agentChatTest', endpoint); }}>
        <label>{tr('API base URL', 'Базовый адрес API')}<input className="agdv-input" type="url" required
          value={endpoint.baseUrl} disabled={status?.busy} onChange={event => edit('baseUrl', event.target.value)} /></label>
        <div className="api-settings-fields">
          <label>{tr('Model', 'Модель')}<input className="agdv-input" required placeholder={tr('Model ID', 'ID модели')}
            value={endpoint.model} disabled={status?.busy} onChange={event => edit('model', event.target.value)} /></label>
          <label>{tr('API key (optional)', 'Ключ API (необязательно)')}<input className="agdv-input" type="password" autoComplete="off"
            value={endpoint.apiKey} disabled={status?.busy} onChange={event => edit('apiKey', event.target.value)} /></label>
        </div>
        <div className="api-settings-footer">
          {status?.error && <small role="alert">{status.error}</small>}
          <Button size="sm" type="submit" disabled={status?.busy}><Plug size={15} aria-hidden="true" />{tr('Test connection', 'Проверить подключение')}</Button>
        </div>
      </form>
    </div>
  </div>;
}
