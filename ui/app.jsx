import './react-global.js';
import './design/bundle.js';
import React, { useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Bot, CircleCheck, CircleGauge, Cloud, Database, Folder, ListChecks, MessageSquare, Moon, Play, RefreshCw, ScanLine, Settings, Sparkles, Square, Sun, TriangleAlert, X } from 'lucide-react';
import '@fontsource-variable/inter/wght.css';
import './app.css';
import Workspace from './workspace.jsx';
import AgentChat, { AgentProviderSettings } from './agent-chat.jsx';
import HistoryControl from './history.jsx';
import { FileTree, home } from './files.jsx';
import { Language, useLocale } from './locale.jsx';

const { Button, IconButton } = window.AGDV;
const sections = [
  { id: 'files', label: ['Files', 'Файлы'], icon: Folder },
  { id: 'health', label: ['Health', 'Здоровье'], icon: CircleGauge },
  { id: 'placement', label: ['Plan', 'План'], icon: ListChecks }
];
const host = window.chrome?.webview;
const send = (type, data = {}) => host?.postMessage({ type, ...data });
function Glyph({ icon: Icon }) {
  return <Icon size={16} strokeWidth={2} aria-hidden="true" />;
}

function App() {
  const [language, setLanguage] = useState(() => localStorage.getItem('diskmaster-language') === 'ru' ? 'ru' : 'en');
  return <Language.Provider value={language}><Application setLanguage={setLanguage} /></Language.Provider>;
}

function Application({ setLanguage }) {
  const { tr, language, number, date } = useLocale();
  const size = bytes => {
    if (bytes == null) return '—';
    const units = tr(['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'], ['Б', 'КиБ', 'МиБ', 'ГиБ', 'ТиБ', 'ПиБ']);
    let unit = 0;
    while (bytes >= 1024 && unit < units.length - 1) { bytes /= 1024; unit++; }
    return `${number(bytes, { maximumFractionDigits: 2 })} ${units[unit]}`;
  };
  const [view, setView] = useState('files');
  const [volumes, setVolumes] = useState([]);
  const [checked, setChecked] = useState(null);
  const [status, setStatus] = useState({ text: '', loading: true });
  const [progress, setProgress] = useState(null);
  const [data, setData] = useState({});
  const [activity, setActivity] = useState({ busy: false, stopping: false, text: '' });
  const [notice, setNotice] = useState('');
  const [chatRequest, setChatRequest] = useState(null);
  const [chatOpen, setChatOpen] = useState(false);
  const [chatSelection, setChatSelection] = useState(() => {
    try { return JSON.parse(localStorage.getItem('diskmaster-chat-model') ?? 'null'); }
    catch { return null; }
  });
  const [fileOrder, setFileOrder] = useState({ key: 'name', down: false });
  const [sourceFilter, setSourceFilter] = useState('');
  const [theme, setTheme] = useState(() => localStorage.getItem('diskmaster-theme') === 'light' ? 'light' : 'dark');
  const [navigation, setNavigation] = useState({ items: [home], position: 0 });
  const [elapsed, setElapsed] = useState(0);
  const [tipDismissed, setTipDismissed] = useState(() => localStorage.getItem('diskmaster-first-run-tip-dismissed') === '1');
  const statusRef = useRef(null);
  const scanFocus = useRef(false);
  const scanDetails = useRef(null);
  const scanDialog = useRef(null);
  const settingsDialog = useRef(null);
  const indexDialog = useRef(null);
  const agentSettingsDialog = useRef(null);
  const agentRequestDialog = useRef(null);
  const chatToggle = useRef(null);
  const sourcesDialog = useRef(null);
  const connectionsDialog = useRef(null);
  const healthRequest = useRef(null);
  const indexVersion = useRef(null);
  const browseRequest = useRef(null);
  const browseCache = useRef(new Map());
  const fileQuerySequence = useRef(0);
  const activeSearch = useRef(null);

  useEffect(() => {
    const receive = ({ data }) => {
      switch (data.type) {
        case 'volumes':
          setVolumes(data.volumes);
          break;
        case 'connectionSources':
          setData(old => old.connections?.checkedAt && !data.fromScan ? old : ({
            ...old, connections: { ...old.connections, entries: data.entries }
          }));
          break;
        case 'cloudProviders': setData(old => ({ ...old, cloudProviders: data.providers })); break;
        case 'theme': setTheme(data.value); break;
        case 'lastScan': setData(old => ({ ...old, lastScan: data.created })); break;
        case 'status':
          setStatus(data);
          if (!data.scanning || data.stopping) setProgress(null);
          if (!data.scanning && scanFocus.current) {
            scanFocus.current = false;
            requestAnimationFrame(() => statusRef.current?.focus());
          }
          break;
        case 'progress': setProgress(data); break;
        case 'clearReport':
          activeSearch.current = null;
          healthRequest.current = null;
          browseRequest.current = null;
          fileQuerySequence.current++;
          setData(old => ({ ...old, searchResults: null, browseResults: null, healthPending: false, fileQuery: null }));
          setNotice('');
          break;
        case 'workspaceProgress': setActivity(old => ({ ...old, progress: data })); break;
        case 'workspaceStatus':
          setActivity(data);
          if (data.busy) setNotice('');
          break;
        case 'workspaceError':
          setNotice(data.text);
          break;
        case 'workspaceNotice': setNotice(data.text); break;
        case 'agentConnection':
          setData(old => ({ ...old, agentConnection: data }));
          break;
        case 'clearDuplicates': setData(old => ({ ...old, duplicates: null })); break;
        case 'indexStatus':
          if (indexVersion.current === data.version) {
            setData(old => ({ ...old, indexStatus: data }));
            break;
          }
          indexVersion.current = data.version;
          browseRequest.current = null;
          browseCache.current.clear();
          fileQuerySequence.current++;
          if (data.background) {
            const search = activeSearch.current;
            setData(old => ({ ...old, indexStatus: data, fileQuery: search ? { pending: true } : null }));
            if (search) send('search', { ...search, offset: 0, request: fileQuerySequence.current });
            break;
          }
          activeSearch.current = null;
          setData(old => ({ ...old, indexStatus: data, searchResults: null, browseResults: null, fileQuery: null }));
          break;
        case 'browseResults': {
          if (data.request !== fileQuerySequence.current) break;
          const cache = browseCache.current;
          if (cache.size >= 24) cache.delete(cache.keys().next().value);
          const listing = { ...data, version: indexVersion.current };
          cache.set(data.key + ':' + data.offset, listing);
          setData(old => ({ ...old, browseResults: listing, fileQuery: null }));
          break;
        }
        case 'searchResults':
          if (data.request === fileQuerySequence.current)
            setData(old => ({ ...old, searchResults: data, fileQuery: null }));
          break;
        case 'fileQuery':
          if (data.request === fileQuerySequence.current) {
            browseRequest.current = null;
            setData(old => ({ ...old, fileQuery: data.cancelled ? { cancelled: true } : { error: data.error } }));
          }
          break;
        case 'healthReady':
          healthRequest.current = null;
          setData(old => ({ ...old, health: old.health ? { ...old.health, version: null } : null,
            indexStatus: old.indexStatus ? { ...old.indexStatus } : null }));
          break;
        case 'health':
        case 'healthError':
          if (healthRequest.current === data.version)
            setData(old => data.type === 'health' ? ({ ...old, health: data, healthPending: false, healthError: null })
              : ({ ...old, healthPending: false, healthError: data.error }));
          break;
        case 'setup':
        case 'connections':
        case 'duplicates':
        case 'agentFolders': setData(old => ({ ...old, [data.type]: data })); break;
        case 'cleanupMarks': setData(old => ({ ...old, cleanupMarks: data.items })); break;
        case 'aiFolders': setData(old => ({ ...old, aiFolders: data.items })); break;
        case 'projects':
          browseRequest.current = null;
          browseCache.current.clear();
          fileQuerySequence.current++;
          setData(old => ({ ...old, projects: data, browseResults: null, fileQuery: null }));
          if (data.action === 'projectCreate' || data.action === 'projectDelete') {
            setNavigation(old => ({
              items: [...old.items.slice(0, old.position + 1), { ...home, projectId: data.selected || null }],
              position: old.position + 1
            }));
          }
          break;
        case 'agentRequestOpened':
          setData(old => ({ ...old, pendingAgent: data }));
          break;
        case 'agentRequestEnded':
          setData(old => ({ ...old, pendingAgent: null }));
          setNotice(data.text);
          break;
        case 'agentPlan':
          if (data.reveal) setView('placement');
          setData(old => ({
            ...old, currentPlan: data.id >= (old.currentPlan?.id ?? 0) ? data : old.currentPlan,
            pendingAgent: data.received && data.request?.client !== 'api' ? null : old.pendingAgent
          }));
          break;
        case 'plan':
          setData(old => data.id >= (old.currentPlan?.id ?? 0) ? { ...old, currentPlan: data } : old);
          break;
        case 'agentChatStatus':
          setData(old => ({ ...old, chatBusy: data.busy }));
          break;
        case 'nativeAgentConnection':
          setData(old => ({ ...old, nativeConnections: { ...old.nativeConnections, [data.provider]: data } }));
          break;
        case 'agentConnectionStatus':
          setData(old => ({ ...old, apiStatus: data,
            apiConnected: data.disconnected ? false : !!data.model || old.apiConnected }));
          break;
      }
    };
    host?.addEventListener('message', receive);
    if (host) send('ready', { language });
    else setStatus({ text: tr('Open DiskMaster in the Windows app.', 'Откройте DiskMaster в приложении Windows.') });
    return () => host?.removeEventListener('message', receive);
  }, []);
  useEffect(() => {
    document.documentElement.dataset.theme = theme;
    localStorage.setItem('diskmaster-theme', theme);
  }, [theme]);
  useEffect(() => {
    document.documentElement.lang = language;
    localStorage.setItem('diskmaster-language', language);
    send('setLanguage', { language });
  }, [language]);

  const busy = status.scanning || status.loading || activity.busy;
  useEffect(() => {
    const version = data.indexStatus?.version;
    if (view !== 'health' || status.scanning || version == null ||
        healthRequest.current === version || data.health?.version === version) return;
    healthRequest.current = version;
    setData(old => ({ ...old, healthPending: true, healthError: null }));
    send('health', { version });
  }, [view, status.scanning, data.indexStatus, data.health?.version]);
  useEffect(() => {
    if (!activity.busy) { setElapsed(0); return; }
    const started = Date.now();
    setElapsed(0);
    const timer = setInterval(() => setElapsed(Math.floor((Date.now() - started) / 1000)), 1000);
    return () => clearInterval(timer);
  }, [activity.busy]);
  const scanText = status.saving ? status.text : status.stopping ? tr('Stopping scan…', 'Завершаем обход')
    : progress?.total != null ? `${progress.volume} · ${tr('Groups scanned', 'Обработано групп')} ${progress.completed}/${progress.total}`
    : progress ? `${progress.volume} · ${progress.cloud ? tr('Reading cloud metadata', 'Читаем метаданные облака') : tr('Reading top-level folders', 'Читаем папки верхнего уровня')}`
    : status.text;
  const showFirstRunTip = view === 'files' && !busy && data.indexStatus?.entries.length === 0 && !tipDismissed;
  const location = navigation.items[navigation.position];
  const projectView = location.projectId || null;
  const rootsById = new Map();
  for (const item of data.indexStatus?.entries ?? [])
    rootsById.set(item.id, { source: item.id, root: item.name, path: item.name, cloud: item.cloud });
  for (const item of volumes)
    rootsById.set(item.id, { source: item.id, root: item.name, path: item.name, cloud: false });
  for (const item of data.connections?.entries ?? [])
    if (item.backend !== 'union')
      rootsById.set(item.id, { source: item.id, root: item.name, path: item.name, cloud: true });
  const roots = [...rootsById.values()];
  const locationKey = (entry, order, filter) => JSON.stringify([
    [entry.source, entry.path, entry.projectId, entry.original, entry.source ? '' : filter], order.key, order.down
  ]);
  const key = locationKey(location, fileOrder, sourceFilter);
  const queryFiles = (type, args) => {
    if (type === 'search') activeSearch.current = args;
    const request = ++fileQuerySequence.current;
    setData(old => ({ ...old, fileQuery: { pending: true } }));
    send(type, { ...args, request });
  };
  const readLocation = (entry, offset = 0, order = fileOrder, filter = sourceFilter) => {
    if (!entry.source && entry.projectId) return;
    const key = locationKey(entry, order, filter);
    browseRequest.current = key;
    const cached = browseCache.current.get(key + ':' + offset);
    if (cached) {
      fileQuerySequence.current++;
      setData(old => ({ ...old, browseResults: cached, fileQuery: null }));
      return;
    }
    queryFiles(entry.source ? 'browse' : 'library', {
      source: entry.source || filter, path: entry.path, offset, key, orderBy: order.key, descending: order.down,
      hideLinked: !entry.projectId && !entry.original
    });
  };
  useEffect(() => {
    if (view === 'files' && !busy && data.indexStatus && !data.searchResults &&
        (data.browseResults?.key !== key || data.browseResults?.version !== data.indexStatus.version)
        && !activeSearch.current && browseRequest.current !== key)
      readLocation(location);
  }, [view, busy, data.indexStatus, data.browseResults, data.searchResults, data.fileQuery?.cancelled, key]);
  useEffect(() => {
    if (view === 'files' && !busy && data.fileQuery?.cancelled && activeSearch.current)
      queryFiles('search', activeSearch.current);
  }, [view, busy, data.fileQuery?.cancelled]);
  useEffect(() => {
    if (!data.pendingAgent || busy) return;
    const timer = setInterval(() => send('agentCheck'), 2000);
    return () => clearInterval(timer);
  }, [data.pendingAgent, busy]);
  const changeFileOrder = next => {
    setFileOrder(next);
    if (!data.searchResults) readLocation(location, 0, next);
  };
  const openLocation = (entry, filter = sourceFilter) => {
    activeSearch.current = null;
    fileQuerySequence.current++;
    setData(old => ({ ...old, searchResults: null, browseResults: null, fileQuery: null }));
    browseRequest.current = null;
    readLocation(entry, 0, fileOrder, filter);
  };
  const navigate = (entry, filter = sourceFilter) => {
    if (busy) return;
    setView('files');
    if (locationKey(location, fileOrder, filter) !== locationKey(entry, fileOrder, filter))
      setNavigation({ items: [...navigation.items.slice(0, navigation.position + 1), entry], position: navigation.position + 1 });
    openLocation(entry, filter);
  };
  const history = {
    back: navigation.position > 0, forward: navigation.position + 1 < navigation.items.length,
    go: offset => {
      const position = navigation.position + offset;
      if (busy || !navigation.items[position]) return;
      setNavigation({ ...navigation, position });
      openLocation(navigation.items[position]);
    }
  };
  const goTo = next => {
    setNotice('');
    setView(next);
    if (next === 'placement' && !busy) send('agentOpen');
  };
  const openProject = id => {
    if (busy) return;
    setNotice('');
    navigate({ ...home, projectId: id });
  };
  const filterSource = value => {
    if (busy) return;
    sourcesDialog.current?.close();
    setSourceFilter(value);
    navigate(home, value);
  };
  const openEntry = (entry, inProject = false) => {
    const root = rootsById.get(entry.sourceId ?? entry.source);
    if (!root) {
      setNotice(tr('Connect the storage source to open this path.', 'Подключите хранилище, чтобы открыть этот путь.'));
      return;
    }
    const separator = root.cloud ? '/' : '\\';
    const path = entry.directory
      ? (entry.path === root.root || entry.path.endsWith(separator) ? entry.path : entry.path + separator)
      : entry.path.slice(0, Math.max(root.root.length, entry.path.lastIndexOf(separator) + 1));
    navigate({ ...root, path, projectId: inProject ? projectView : null, projectPath: inProject ? path : null, original: !inProject });
  };
  const openAgent = (project = null, mode = 'organize') => {
    const text = mode === 'space'
      ? tr('Analyze the full DiskMaster index and prepare a cleanup plan with concrete indexed targets.',
        'Изучи весь индекс DiskMaster и подготовь план очистки с конкретными объектами из индекса.')
      : tr('Analyze the full DiskMaster index and prepare a reorganization plan with concrete indexed targets.',
        'Изучи весь индекс DiskMaster и подготовь план реорганизации с конкретными объектами из индекса.');
    const focus = project ? tr(' Focus on the virtual project ', ' Учти виртуальный проект ') + project.name + '.' : '';
    setChatRequest({ text: text + focus, mode, project: project?.id ?? null, origin: view });
    setChatOpen(true);
  };
  const scanSources = [...volumes, ...(data.connections?.entries ?? []).filter(item => item.backend !== 'union')];
  const indexes = data.indexStatus?.entries ?? [];
  const partialIndex = indexes.some(item => item.partial || item.needsRefresh)
    || scanSources.some(item => !indexes.some(index => index.id === item.id));
  const indexLabel = !data.indexStatus ? tr('Index status pending', 'Проверяем индекс')
    : !indexes.length ? tr('No indexed sources', 'Нет источников в индексе')
    : partialIndex ? tr('Partial index', 'Неполный индекс') : tr('Index complete', 'Индекс полный');
  const indexIcon = !indexes.length ? Database : partialIndex ? TriangleAlert : CircleCheck;
  const latestIndex = indexes.reduce((latest, item) => !latest || item.updated > latest ? item.updated : latest, null);
  const agentWorking = data.chatBusy || data.pendingAgent;
  const agentConnected = data.apiConnected || Object.values(data.nativeConnections ?? {}).some(({ result }) =>
    result?.signedIn && !result.error && result.modelAvailable !== false);
  const agentStatus = agentWorking ? tr('Working', 'Работает') : agentConnected ? tr('Connected', 'Подключён') : '';
  const agentSettingsLabel = tr('Agent connections', 'Подключения агентов');
  const closeChat = () => {
    setChatOpen(false);
    chatToggle.current?.focus();
  };
  const scanChoices = scanSources.map(item => item.id).filter(id => checked == null || checked.includes(id));
  const openScan = () => {
    scanDialog.current.showModal();
    send('refresh');
  };
  const openConnections = () => {
    settingsDialog.current.close();
    setNotice('');
    connectionsDialog.current.showModal();
    if (!busy) send('connections');
  };
  const openAgentSettings = () => {
    settingsDialog.current.close();
    agentSettingsDialog.current.showModal();
  };
  const keyboardTabs = event => {
    if (event.target.getAttribute('role') !== 'tab') return;
    const current = sections.findIndex(item => item.id === view);
    const target = ({ ArrowLeft: (current + sections.length - 1) % sections.length,
      ArrowRight: (current + 1) % sections.length, Home: 0, End: sections.length - 1 })[event.key];
    if (target == null) return;
    event.preventDefault();
    goTo(sections[target].id);
    event.currentTarget.querySelectorAll('[role="tab"]')[target]?.focus();
  };
  const chooseTheme = value => { setTheme(value); send('setTheme', { value }); };
  const preference = type => {
    const dark = type === 'theme';
    const group = dark ? tr('Theme', 'Тема') : tr('Language', 'Язык');
    const choices = dark ? [
      ['dark', tr('Dark', 'Тёмная'), <Glyph icon={Moon} />], ['light', tr('Light', 'Светлая'), <Glyph icon={Sun} />]
    ] : [['ru', 'Русский', 'RU'], ['en', 'English', 'EN']];
    return <div role="group" aria-label={group} className={'preference-switch ' + (dark ? 'theme-switch' : '')}>
      {choices.map(([value, label, content]) => <button type="button" key={value} aria-label={label} title={label}
        aria-pressed={value === (dark ? theme : language)} onClick={() => dark ? chooseTheme(value) : setLanguage(value)}>{content}</button>)}
    </div>;
  };

  return <div className="workspace" data-view={view}>
      <a className="skip-link" href="#workspace-main" onClick={event => {
        event.preventDefault();
        document.getElementById('workspace-main').focus();
      }}>{tr('Skip to workspace', 'К рабочей области')}</a>
      <header className="tool-dock">
        <div className="main-tabs" role="tablist" aria-label={tr('Sections', 'Разделы')} onKeyDown={keyboardTabs}>
          {sections.map(({ id, label, icon }) => <button key={id} type="button" role="tab" id={`tab-${id}`}
            aria-selected={view === id} tabIndex={view === id ? 0 : -1}
            aria-controls="workspace-panel" onClick={() => goTo(id)}><Glyph icon={icon} />{tr(...label)}</button>)}
        </div>
        <div className="dock-settings">
          <IconButton label={tr('Settings', 'Настройки')} variant="ghost" aria-haspopup="dialog"
            onClick={() => settingsDialog.current.showModal()}><Glyph icon={Settings} /></IconButton>
        </div>
        <div className="actions dock-tools" role="group" aria-label={tr('Index actions', 'Действия с индексом')}>
          {status.scanning ? <Button variant="outline" disabled={status.stopping || status.saving} onClick={() => send('cancel')}>
            <Glyph icon={Square} />{tr('Stop', 'Остановить')}
          </Button> : activity.busy ? <Button variant="outline" disabled={activity.stopping} onClick={() => send('cancelWorkspace')}>
            <Glyph icon={Square} />{activity.stopping ? tr('Stopping…', 'Завершаем операцию') : tr('Stop', 'Остановить')}
          </Button> : <Button disabled={busy} onClick={openScan}><Glyph icon={ScanLine} />{tr('Scan', 'Сканировать')}</Button>}
          <Button variant="outline" disabled={busy} aria-label={tr('Refresh', 'Обновить')}
            title={tr('Update indexed files and storage usage', 'Обновить файлы индекса и занятое место')} onClick={() => send('refresh')}>
            <Glyph icon={RefreshCw} /><span>{tr('Refresh', 'Обновить')}</span>
          </Button>
        </div>
        <div className="scan-summary">
          <Button variant="ghost" size="sm" className="index-status" data-complete={!!indexes.length && !partialIndex || undefined}
            aria-haspopup="dialog" onClick={() => indexDialog.current.showModal()}>
            <Glyph icon={indexIcon} />{indexLabel}
          </Button>
          {(data.lastScan || latestIndex) && <time dateTime={data.lastScan || latestIndex}
            title={data.lastScan ? tr('Last scan', 'Последнее сканирование') : tr('Last indexed', 'Последняя индексация')}>
            {date(data.lastScan || latestIndex, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })}
          </time>}
          <HistoryControl host={host} send={send} view={view} size={size} />
        </div>
      </header>
      <aside className="storage-sidebar">
        <FileTree roots={roots} selected={sourceFilter} filter={filterSource} busy={busy} />
      </aside>
      <main id="workspace-main" tabIndex="-1">
      <h1 className="visually-hidden">DiskMaster</h1>
      {!status.scanning && <div className="status compact"><span role="status" tabIndex="-1" ref={statusRef}>
        {activity.busy ? activity.text : notice}
      </span></div>}
      {activity.busy && <div className="workspace-progress" aria-live="polite">
        {activity.progress?.total > 0
          ? <progress className="scan-track" aria-label={tr('Operation progress', 'Ход операции')} value={activity.progress.completed} max={activity.progress.total} />
          : <div className="scan-track indeterminate"><span /></div>}
        <span className="muted">{activity.progress?.total > 0
          ? `${tr('Processed', 'Обработано')} ${activity.progress.completed}/${activity.progress.total}`
          : `${tr('Elapsed', 'Прошло')} ${String(Math.floor(elapsed / 60)).padStart(2, '0')}:${String(elapsed % 60).padStart(2, '0')}`}</span>
      </div>}
      {status.scanning && <div className="scan-progress">
        <div className="scan-detail-row">
          <span className="scan-current muted" role="status" title={scanText}>{scanText}</span>
          <Button variant="ghost" size="sm" disabled={status.saving} onClick={() => scanDetails.current.showModal()}>{tr('Scan details', 'Что сканируется')}</Button>
        </div>
        {progress?.total > 0
          ? <progress className="scan-track" aria-label={tr('Scan progress', 'Ход сканирования')} value={progress.completed} max={progress.total} />
          : <div className="scan-track indeterminate" role="progressbar" aria-label={tr('Preparing scan', 'Подготовка обхода')}><span /></div>}
        <dialog className="scan-dialog" ref={scanDetails} aria-labelledby="scan-dialog-title">
          <div className="dialog-heading">
            <h2 id="scan-dialog-title">{tr('Scan details', 'Что сканируется')}</h2>
            <IconButton label={tr('Close', 'Закрыть')} autoFocus onClick={() => scanDetails.current.close()}><Glyph icon={X} /></IconButton>
          </div>
          <div className="current-path" tabIndex="0">{progress?.path || (status.stopping ? tr('Stopping scan…', 'Завершаем обход.') : tr('Waiting for scan to start…', 'Ожидаем начало обхода.'))}</div>
        </dialog>
      </div>}
        <section id="workspace-panel" role="tabpanel" aria-labelledby={`tab-${view}`}>
        <Workspace view={view} data={data} volumes={volumes} busy={busy} send={send} queryFiles={queryFiles} size={size} goTo={goTo}
          openAgent={openAgent} openEntry={openEntry}
          projectView={projectView} openProject={openProject}
          browser={{ location, roots, navigate, history, readLocation, order: fileOrder, changeOrder: changeFileOrder,
            sourceFilter, key, openSources: () => sourcesDialog.current.showModal() }}
          closeSearch={() => {
            activeSearch.current = null;
            fileQuerySequence.current++;
            setData(old => ({ ...old, searchResults: null, fileQuery: null }));
          }} />
        </section>
      </main>
      {showFirstRunTip && <div className="search-toast">
        <p role="status">{tr('Scan a drive or cloud source to browse files, search, and see storage totals.', 'Чтобы увидеть файлы, поиск и сводки, нажмите «Сканировать» и выберите диски или облака.')}</p>
        <IconButton label={tr('Dismiss scan tip', 'Закрыть подсказку о сканировании')} onClick={() => {
          setTipDismissed(true);
          localStorage.setItem('diskmaster-first-run-tip-dismissed', '1');
        }}><Glyph icon={X} /></IconButton>
      </div>}
      <dialog className="tool-dialog" ref={sourcesDialog} aria-labelledby="sources-title">
        <div className="dialog-heading"><h2 id="sources-title">{tr('Source filters', 'Фильтры источников')}</h2>
          <IconButton label={tr('Close', 'Закрыть')} onClick={() => sourcesDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        <FileTree roots={roots} selected={sourceFilter} filter={filterSource} busy={busy} />
      </dialog>
      <dialog className="tool-dialog" ref={scanDialog} aria-labelledby="scan-title">
        <div className="dialog-heading"><h2 id="scan-title">{tr('Scan sources', 'Источники сканирования')}</h2>
          <IconButton label={tr('Close', 'Закрыть')} onClick={() => scanDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        <p className="muted">{tr('Existing local indexes are reconciled. Unchanged file records are kept. Cloud sources require a metadata listing.',
          'Локальные индексы сверяются. Записи неизменённых файлов сохраняются. Для облаков нужен список метаданных.')}</p>
        <div className="source-checklist">{scanSources.map(item => <label key={item.id}>
          <input type="checkbox" checked={scanChoices.includes(item.id)}
            onChange={() => setChecked(scanChoices.includes(item.id) ? scanChoices.filter(id => id !== item.id) : [...scanChoices, item.id])} />
          <strong>{item.name}</strong><span>{item.quotaKind === 1 ? tr('Cloud', 'Облако') : tr('Drive', 'Диск')}{item.free != null ? ' · ' + size(item.free) + tr(' free', ' свободно') : ''}</span>
        </label>)}</div>
        <div className="actions dialog-actions">
          <Button disabled={busy || scanChoices.length === 0} onClick={() => {
            scanDialog.current.close();
            scanFocus.current = true;
            send('scan', { ids: scanChoices });
          }}><Glyph icon={Play} />{tr('Start scan', 'Начать сканирование')}</Button>
        </div>
      </dialog>
      <dialog className="tool-dialog" ref={indexDialog} aria-labelledby="index-title">
        <div className="dialog-heading"><h2 id="index-title">{tr('Index status', 'Статус индекса')}</h2>
          <IconButton label={tr('Close', 'Закрыть')} onClick={() => indexDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        <p>{indexLabel}</p>
        {(indexes.some(item => item.cloud && item.files > 0) || data.health?.bySource?.some(part => part.allocationUnknown)) &&
          <p className="muted">{tr('Category totals include logical sizes where allocation is unavailable.',
            'Если занятое место неизвестно, в сумме учтён размер файла.')}</p>}
        <ul className="report-history">{scanSources.filter(item => !indexes.some(index => index.id === item.id)).map(item => <li key={item.id}>
          <div><strong>{item.name}</strong><p className="muted">{tr('Not indexed', 'Источник не индексирован')}</p></div>
        </li>)}{indexes.map(item => <li key={item.id}>
          <div><strong>{item.name}</strong><p className="muted">{tr(number(item.files) + ' files', 'Файлов: ' + number(item.files))}
            {' · '}{date(item.updated, { dateStyle: 'short', timeStyle: 'short' })}
            {item.partial && tr(' · Partial', ' · Частичный индекс')}
            {item.needsRefresh && tr(' · Reconciliation needed', ' · Требуется сверка')}</p></div>
        </li>)}</ul>
      </dialog>
      <dialog className="tool-dialog a3-dialog" ref={settingsDialog} aria-labelledby="settings-title">
        <div className="dialog-heading"><h2 id="settings-title">{tr('Settings', 'Настройки')}</h2>
          <IconButton label={tr('Close', 'Закрыть')} variant="ghost" onClick={() => settingsDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        <div className="settings-options">
          <div className="settings-row"><span>{tr('Theme', 'Тема')}</span>{preference('theme')}</div>
          <div className="settings-row"><span>{tr('Language', 'Язык')}</span>{preference('language')}</div>
          <div className="settings-row"><span>{tr('External storage', 'Внешние хранилища')}</span>
            <Button variant="outline" size="sm" onClick={openConnections}><Glyph icon={Cloud} />{tr('Connections', 'Подключения')}</Button></div>
          <div className="settings-row"><span>{tr('Agents', 'Агенты')}</span>
            <Button variant="outline" size="sm" onClick={openAgentSettings}>
              <Glyph icon={ListChecks} />{tr('Agent setup', 'Подключить агента')}
            </Button></div>
        </div>
      </dialog>
      <dialog className="tool-dialog a3-dialog" ref={agentSettingsDialog} aria-labelledby="agent-settings-title">
        <div className="dialog-heading"><h2 id="agent-settings-title">{agentSettingsLabel}</h2>
          <IconButton label={tr('Close', 'Закрыть')} variant="ghost" onClick={() => agentSettingsDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        <AgentProviderSettings send={send} selection={chatSelection} native={data.nativeConnections} status={data.apiStatus}
          apiConnected={data.apiConnected} clearNative={provider =>
            setData(old => ({ ...old, nativeConnections: { ...old.nativeConnections, [provider]: {} } }))} />
        <div className="agent-settings-footer">
          <Button variant="ghost" size="sm" onClick={() => { agentSettingsDialog.current.close(); settingsDialog.current.showModal(); }}>
            {tr('Back to Settings', 'К настройкам')}
          </Button>
        </div>
      </dialog>
      <dialog className="tool-dialog a3-dialog" ref={agentRequestDialog} aria-labelledby="agent-request-title">
        <div className="dialog-heading"><h2 id="agent-request-title">{tr('Request agent', 'Запросить агента')}</h2>
          <IconButton label={tr('Close', 'Закрыть')} variant="ghost" onClick={() => agentRequestDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        <div className="agent-mode-picker">
          <Button variant="outline" disabled={!!agentWorking} onClick={() => { agentRequestDialog.current.close(); openAgent(null, 'space'); }}>
            <Glyph icon={ListChecks} />{tr('Cleanup plan', 'План очистки')}
          </Button>
          <Button variant="outline" disabled={!!agentWorking} onClick={() => {
            agentRequestDialog.current.close();
            openAgent(view === 'files' ? data.projects?.items?.find(item => item.id === projectView) : null);
          }}>
            <Glyph icon={Folder} />{tr('Reorganize', 'Реорганизация')}
          </Button>
        </div>
      </dialog>
      <dialog className="tool-dialog connections-dialog" ref={connectionsDialog} aria-labelledby="connections-title"
        onClose={() => { if (data.setup?.question) send('connectCancel'); }}>
        <div className="dialog-heading"><h2 id="connections-title">{tr('Connections', 'Подключения')}</h2>
          <IconButton label={tr('Close', 'Закрыть')} onClick={() => connectionsDialog.current.close()}><Glyph icon={X} /></IconButton></div>
        {(activity.busy || notice) && <p role="status">{activity.busy ? activity.text : notice}</p>}
        <Workspace view="connections" data={data} busy={busy} send={send} size={size} goTo={goTo} />
      </dialog>
      <aside className="agent-launcher" aria-label={tr('Agent controls', 'Управление агентом')}>
        <IconButton label={agentStatus ? agentSettingsLabel + ' · ' + agentStatus : agentSettingsLabel}
          className="agent-connection-button" variant="ghost" aria-haspopup="dialog"
          onClick={() => agentSettingsDialog.current.showModal()}>
          <Glyph icon={Bot} />
          <span className="agent-indicator" data-working={!!agentWorking || undefined} data-connected={!!agentConnected || undefined} />
        </IconButton>
        <span className="agent-launcher-divider" aria-hidden="true" />
        <button type="button" ref={chatToggle} className="agent-icon" aria-label={tr('Agent chat', 'Чат с агентом')}
          title={tr('Agent chat', 'Чат с агентом')} aria-expanded={chatOpen} aria-controls="agent-chat-dock"
          onClick={() => setChatOpen(open => !open)}><Glyph icon={MessageSquare} /></button>
        <IconButton label={tr('Request cleanup or reorganization', 'Запросить очистку или реорганизацию')} variant="ghost" aria-haspopup="dialog" disabled={!!agentWorking}
          onClick={() => agentRequestDialog.current.showModal()}><Glyph icon={Sparkles} /></IconButton>
      </aside>
      <AgentChat open={chatOpen} close={closeChat} openSettings={openAgentSettings} send={send} origin={view} request={chatRequest}
        selection={chatSelection} setSelection={setChatSelection}
        project={view === 'files' ? data.projects?.items?.find(item => item.id === projectView) : null}
        folder={view === 'files' && location.source && location.path ? { source: location.source, path: location.path } : null}
        review={() => {
          closeChat();
          goTo('placement');
        }} />
  </div>;
}

createRoot(document.getElementById('root')).render(<App />);
