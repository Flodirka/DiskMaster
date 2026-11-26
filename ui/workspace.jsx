import React, { useEffect, useState } from 'react';
import { FolderKanban, ListFilter, PanelLeft, Plus, Search, Sparkles } from 'lucide-react';
import { fileKind, useLocale } from './locale.jsx';
import { FileAddress, FileItems, FileViews, home } from './files.jsx';
import { SelectField } from './controls.jsx';
import AgentPanel from './agent.jsx';
import Health from './health.jsx';
import Projects from './projects.jsx';
import { CleanupMark } from './cleanup.jsx';

const { Badge, Button, Card, IconButton } = window.AGDV;
const categories = ['Аудио', 'Видео', 'Изображения', 'Документы', 'Архивы', 'Исполняемые файлы', 'Игры', 'Программы', 'Системные', 'Прочее'];

export default function Workspace({ view, data, volumes = [], busy, send, queryFiles, size, goTo, browser, closeSearch,
  openAgent, openEntry, projectView, openProject }) {
  const { tr, language, date, number } = useLocale();
  const providerLabel = item => item?.description || item?.name || tr('Unknown provider', 'Неизвестный провайдер');
  const [selectedCloud, setSelectedCloud] = useState([]);
  const [query, setQuery] = useState('');
  const [category, setCategory] = useState('');
  const [selected, setSelected] = useState([]);
  const [projectChoice, setProjectChoice] = useState('');
  const [reserve, setReserve] = useState('1');
  const [offline, setOffline] = useState(false);
  const [format, setFormat] = useState(() => localStorage.getItem('diskmaster-file-view') || 'tiles');
  const [globalSearch, setGlobalSearch] = useState(false);
  const [adding, setAdding] = useState(false);
  const [provider, setProvider] = useState('drive');
  const [remoteName, setRemoteName] = useState('');
  const [answer, setAnswer] = useState('');
  const indexes = data.indexStatus?.entries ?? [];
  const search = data.searchResults;
  const connections = data.connections;
  const setup = data.setup?.question;
  const providerList = data.cloudProviders ?? [];
  const providerByBackend = name => providerList.find(item => item.name === name);
  const projectOptions = data.projects?.items ?? [];
  const projectId = projectOptions.find(item => item.id === projectChoice)?.id ?? projectOptions[0]?.id;
  useEffect(() => { if (!data.indexStatus?.background) setSelected([]); }, [data.indexStatus]);
  useEffect(() => { if (connections?.checkedAt) setAdding(false); }, [connections?.checkedAt]);
  useEffect(() => { setAnswer(setup?.default ?? setup?.choices[0]?.value ?? ''); }, [setup]);
  useEffect(() => { localStorage.setItem('diskmaster-file-view', format); }, [format]);
  const update = (setter, item) => setter(old => old.some(x => x.id === item.id)
    ? old.filter(x => x.id !== item.id) : [...old, item]);
  const alone = text => <Card><p className="muted">{text}</p></Card>;
  const find = (offset = 0, kind = category) => queryFiles('search', {
    query, category: kind, offset, source: globalSearch ? '' : browser.location.source || browser.sourceFilter,
    path: globalSearch ? '' : browser.location.path, project: globalSearch ? null : projectView
  });
  const selectForPlan = item => item.id != null && <input type="checkbox"
    aria-label={tr('Select file: ', 'Выбрать файл: ') + item.path} checked={selected.some(file => file.id === item.id)}
    disabled={busy || (selected.length >= 100 && !selected.some(file => file.id === item.id))}
    onChange={() => update(setSelected, item)} />;
  const pager = (page, hasNext, pageChange) => <div className="pagination">
    <Button variant="outline" disabled={busy || page <= 0} onClick={() => pageChange(page - 1)}>{tr('Previous', 'Назад')}</Button>
    <span>{tr('Page', 'Страница')} {page + 1}</span>
    <Button variant="outline" disabled={busy || !hasNext} onClick={() => pageChange(page + 1)}>{tr('Next', 'Далее')}</Button>
  </div>;

  if (view === 'connections') {
    const entries = connections?.entries ?? [];
    const browserSignIn = setup?.name === 'config_is_local';
    const chosen = selectedCloud.filter(id => entries.some(item => item.id === id && item.backend !== 'union'));
    const quotaState = {
      'Квота не проверена': tr('Quota has yet to be checked.', 'Квота не проверена'),
      'Квота получена': tr('Quota retrieved.', 'Квота получена'),
      'Провайдер не вернул свободную квоту': tr('The provider did not report free space.', 'Провайдер не вернул свободную квоту'),
      'Не удалось проверить свободное место. Проверьте интернет и нажмите «Обновить подключения».': tr(
        'Could not check free space. Check your internet connection and select Refresh connections.',
        'Не удалось проверить свободное место. Проверьте интернет и нажмите «Обновить подключения».')
    };
    return <div className="panel-stack">
      {!adding && !setup && <div className="actions">
        <Button disabled={busy || !!setup} onClick={() => setAdding(true)}><Plus size={16} aria-hidden="true" / >{tr('Connect storage', tr('Connect storage', 'Подключить хранилище'))}</Button>
        <Button variant="ghost" disabled={busy || !!setup} onClick={() => send('connections')} >{tr('Refresh connections', tr('Refresh connections', 'Обновить подключения'))}</Button>
        <Button variant="outline" disabled={busy || !chosen.length} onClick={() => send('scanCloud', { ids: chosen })} >{tr('Index selected', tr('Index selected', 'Индексировать выбранные'))}</Button>
      </div>}
      {(adding || setup) && <Card className="panel-stack">
        <h2 >{tr('New connection', tr('New connection', 'Новое подключение'))}</h2>
        {setup ? <form className="panel-stack" onSubmit={event => {
          event.preventDefault();
          if (!busy) send('connectAnswer', { answer: browserSignIn ? 'true' : answer });
        }}>
          {browserSignIn ? <p>{setup.prompt}</p> : <label className="setup-option"><span>{setup.prompt}</span>
            {setup.choices.length ? <SelectField value={answer} onChange={event => setAnswer(event.target.value)} disabled={busy}>
              {setup.choices.map(choice => <option key={choice.value} value={choice.value}>{choice.label}</option>)}
            </SelectField> : <input className="agdv-input" value={answer} onChange={event => setAnswer(event.target.value)} maxLength="1000" disabled={busy} required={setup.required} />}
          </label>}
          <div className="actions"><Button type="submit" disabled={busy}>
            {browserSignIn ? tr('Sign in in browser', 'Войти в браузере') : tr('Continue', 'Продолжить')}
          </Button><Button variant="ghost" onClick={() => { send('connectCancel'); setAdding(false); }} >{tr('Cancel', tr('Cancel', 'Отмена'))}</Button></div>
        </form> : <form className="workspace-form" onSubmit={event => {
          event.preventDefault();
          if (!busy) send('connect', { provider, name: remoteName });
        }}>
          <label >{tr('Provider', tr('Provider', 'Провайдер'))}<SelectField value={provider} onChange={event => setProvider(event.target.value)} disabled={busy || !providerList.length}>
            {providerList.map(item => <option key={item.name} value={item.name}>{providerLabel(item)} · {tr('browser sign-in', 'вход через браузер')}</option>)}
          </SelectField></label>
          {!providerList.length && <p className="muted" >{tr('Could not load providers. Restart DiskMaster.', tr('Could not load providers. Restart DiskMaster.', 'Не удалось получить список провайдеров. Перезапустите DiskMaster.'))}</p>}
          <label >{tr('Connection name', tr('Connection name', 'Имя подключения'))}<input className="agdv-input" value={remoteName} onChange={event => setRemoteName(event.target.value)}
            placeholder={tr('For example, personal', 'Например, personal')} pattern="[A-Za-z0-9][A-Za-z0-9_\x2D]{0,39}" maxLength="40" required disabled={busy} /></label>
          <Button type="submit" disabled={busy} >{tr('Continue', tr('Continue', 'Продолжить'))}</Button>
          <Button variant="ghost" onClick={() => { send('connectCancel'); setAdding(false); }} >{tr('Cancel', tr('Cancel', 'Отмена'))}</Button>
        </form>}
        <p className="muted" >{tr('DiskMaster opens the sign-in page in your browser. The provider shows which permissions it requests.', tr('DiskMaster opens the sign-in page in your browser. The provider shows which permissions it requests.', 'DiskMaster откроет страницу входа в системном браузере. Разрешения покажет сам провайдер.'))}</p>
      </Card>}
      {entries.length > 0 ? <>
        <p className="summary" >{tr('Confirmed free space ', tr('Confirmed free space ', 'Подтверждённый свободный остаток '))}<strong>{size(connections.confirmedFree)}</strong>
          {connections.partial && <Badge tone="active" >{tr('Partial total', tr('Partial total', 'Неполный итог'))}</Badge>}
        </p>
        {connections.partial && <p className="muted" >{tr('The total includes known, independent quotas.', tr('The total includes known, independent quotas.', 'Из суммы исключены неизвестные квоты и подключения, которые могут делить лимит одного провайдера.'))}</p>}
        <div className="volumes">{entries.map(connection => {
          const index = indexes.find(entry => entry.id === connection.id);
          const supported = connection.backend !== 'union';
          return <Card key={connection.id} padding="var(--space-4)">
            <label className="volume-title"><strong>{connection.name}</strong>
              {supported && <input type="checkbox" checked={chosen.includes(connection.id)} disabled={busy} aria-label={tr('Index ', 'Индексировать ') + connection.name}
                onChange={() => setSelectedCloud(old => old.includes(connection.id) ? old.filter(value => value !== connection.id) : [...old, connection.id])} />}
            </label>
            <p className="muted">{providerLabel(providerByBackend(connection.backend) ?? { name: connection.backend })}</p>
            <p className="quota"><strong>{size(connection.free)}</strong> {tr('free', 'свободно')}</p>
            <p className="muted">{tr('Used', 'Занято')} {size(connection.used)} · {tr('total', 'всего')} {size(connection.total)}</p>
            <p className="muted">{connection.backend === 'union' ? tr('To index a Union, select its individual connections.', 'Для общего индекса выберите отдельные подключения Union.')
              : quotaState[connection.state] ?? connection.state}</p>
            {connection.backend === 'union' && <Button variant="outline" size="sm" disabled={busy} onClick={() => send('viewUnion', { id: connection.id })} >{tr('View usage', tr('View usage', 'Открыть размеры'))}</Button>}
            {index && <p className="muted">{tr('Indexed', 'Индекс')} {date(index.updated)}{index.partial ? tr(' · partial', ' · частичный') : ''}</p>}
          </Card>;
        })}</div>
      </> : !adding && !setup && alone(tr('Select Connect storage and choose a provider.', 'Нажмите «Подключить хранилище» и выберите сервис.'))}
    </div>;
  }

  if (view === 'files') {
    const location = browser.location;
    const inFolder = !!location.source;
    const currentProject = projectOptions.find(item => item.id === projectView);
    const atProjectRoot = !!projectView && !inFolder;
    const previous = data.browseResults;
    const sameFolder = previous?.key && JSON.stringify(JSON.parse(previous.key)[0]) === JSON.stringify(JSON.parse(browser.key)[0]);
    const listing = sameFolder ? previous : null;
    const roots = new Map(browser.roots.map(root => [root.source, root]));
    const withSource = item => ({
      ...item, sourceName: roots.get(item.storageId ?? item.source)?.root ?? item.sourceName ?? item.source,
      partial: item.directory && item.partial
    });
    const open = row => {
      if (row.projectId) { openProject(row.projectId); return; }
      const root = roots.get(row.storageId);
      if (root) browser.navigate({ ...root, path: row.path, projectId: location.projectId, projectPath: location.projectPath,
        original: location.original });
    };
    const canSearch = !!indexes.length && projectView !== 'new' &&
      (!inFolder || globalSearch || indexes.some(index => index.id === location.source));
    const canClassifyFolder = inFolder && !location.cloud && location.path !== location.root && indexes.some(index => index.id === location.source);
    const folderRule = canClassifyFolder && data.aiFolders?.find(rule =>
      rule.path.toLowerCase() === location.path.replace(/\\+$/, '').toLowerCase())?.category;
    const orderProps = { order: browser.order, setOrder: browser.changeOrder };
    const mark = item => !item.projectId && <CleanupMark entry={{ source: item.storageId ?? location.source,
      path: item.path, directory: !!item.directory }} marks={data.cleanupMarks} busy={busy} send={send} />;
    const projectRows = !inFolder && !atProjectRoot ? projectOptions
      .filter(project => !browser.sourceFilter || project.entries.some(entry => entry.source === browser.sourceFilter))
      .map(project => ({
        name: project.name, directory: true, projectId: project.id,
        sourceName: [...new Set(project.entries.map(entry => roots.get(entry.source)?.root ?? entry.source))].join(' · ')
      })) : [];
    const entries = [...projectRows, ...(listing?.items ?? []).map(withSource)];
    return <div className="panel-stack explorer">
      <div className="explorer-address">
        <FileAddress {...browser} busy={busy} projectName={currentProject?.name} />
        {canClassifyFolder && <SelectField aria-label={tr('AI folder category', 'Категория ИИ для папки')} value={folderRule || ''} disabled={busy}
            onChange={event => send('aiFolder', { source: location.source, path: location.path, category: event.target.value })}>
            <option value="">{tr('AI category: Automatic', 'Категория ИИ: автоматически')}</option>
            <option value="ai-agents">{tr('Coding agents', 'Агенты для кода')}</option>
            <option value="ai-models">{tr('Local models', 'Локальные модели')}</option>
          </SelectField>}
      </div>
      {projectView !== 'new' && <div className="file-toolbar explorer-toolbar">
        <span className="compact-source-picker">
          <IconButton label={tr('Source filters', 'Фильтры источников')} onClick={browser.openSources}><PanelLeft size={16} aria-hidden="true" /></IconButton>
        </span>
        <form className="file-search" role="search" aria-label={tr('Search files', 'Поиск в файлах')} onSubmit={event => {
          event.preventDefault(); if (!busy && canSearch) find();
        }}>
          <IconButton label={tr('Search', 'Найти')} type="submit" variant="ghost" disabled={busy || !canSearch}>
            <Search size={16} aria-hidden="true" />
          </IconButton>
          <input className="agdv-input" name="query" autoComplete="off" aria-label={tr('Name or path', 'Имя или путь')} value={query}
            maxLength="500" onChange={event => setQuery(event.target.value)}
            placeholder={globalSearch ? tr('Search all sources', 'Поиск по всем источникам') :
              inFolder ? tr('Search this folder', 'Поиск в папке') : atProjectRoot ? tr('Search this project', 'Поиск в проекте') :
              tr('Search the library…', 'Поиск по хранилищам…')} />
          <details className="file-filters">
            <summary aria-label={tr('File filters and sorting', 'Фильтрация и сортировка файлов')}
              title={tr('File filters and sorting', 'Фильтрация и сортировка файлов')}>
              <ListFilter size={16} aria-hidden="true" />
            </summary>
            <div className="file-filter-options">
              {(inFolder || atProjectRoot || browser.sourceFilter) && <label className="inline-check muted">
                <input type="checkbox" checked={globalSearch} onChange={event => setGlobalSearch(event.target.checked)} />
                {tr('Search all sources', 'Поиск по всем источникам')}
              </label>}
              <SelectField aria-label={tr('Category', 'Категория')} value={category} disabled={busy} onChange={event => {
                const value = event.target.value;
                setCategory(value);
                if (!value) { closeSearch(); return; }
                if (canSearch) find(0, value);
              }}>
                <option value="">{tr('All categories', 'Все категории')}</option>{categories.map(value => <option key={value} value={value}>{fileKind(value, language)}</option>)}
              </SelectField>
              {format !== 'table' && <SelectField aria-label={tr('Sort files', 'Сортировка файлов')} value={browser.order.key + ':' + browser.order.down}
                disabled={busy} onChange={event => {
                  const [key, down] = event.target.value.split(':');
                  browser.changeOrder({ key, down: down === 'true' });
                }}>
                {[
                  ['name:false', tr('Name, A to Z', 'Имя · А–Я')], ['name:true', tr('Name, Z to A', 'Имя · Я–А')],
                  ['size:true', tr('Largest first', 'Размер · по убыванию')], ['size:false', tr('Smallest first', 'Размер · по возрастанию')],
                  ['allocated:true', tr('Most space on disk', 'Занято · по убыванию')], ['allocated:false', tr('Least space on disk', 'Занято · по возрастанию')],
                  ['modified:true', tr('Newest first', 'Сначала новые')], ['modified:false', tr('Oldest first', 'Сначала старые')],
                  ['kind:false', tr('Type, A to Z', 'По типу · А–Я')], ['kind:true', tr('Type, Z to A', 'По типу · Я–А')]
                ].map(([id, label]) => <option key={id} value={id}>{label}</option>)}
              </SelectField>}
            </div>
          </details>
        </form>
        <div className="actions file-view-tools">
          <FileViews format={format} setFormat={setFormat} />
          {!atProjectRoot && <IconButton label={tr('New project', 'Новый проект')} variant="outline" disabled={busy} onClick={() => openProject('new')}>
            <Plus size={16} aria-hidden="true" />
          </IconButton>}
        </div>
      </div>}
      {projectView !== 'new' && (selected.length > 0 || search) && <div className="actions">
        {selected.length > 0 && <Button variant="outline" size="sm" onClick={() => goTo('placement')}>
          {tr('Create placement plan', 'Создать план размещения')} ({selected.length})
        </Button>}
        {search && <Button variant="ghost" onClick={closeSearch}>{tr('Back to browsing', 'Назад к просмотру')}</Button>}
      </div>}
      {projectView !== 'new' && ((inFolder && listing?.indexed) || selected.length > 0) && <details className="project-add">
        <summary><FolderKanban size={15} aria-hidden="true" />{tr('Add to project', 'Добавить в проект')}</summary>
        {projectId ? <div className="actions">
          <SelectField aria-label={tr('Project', 'Проект')} value={projectId}
            disabled={busy} onChange={event => setProjectChoice(event.target.value)}>
            {projectOptions.map(item => <option key={item.id} value={item.id}>{item.name}</option>)}
          </SelectField>
          {inFolder && listing?.indexed && <Button variant="outline" size="sm" disabled={busy} onClick={() => send('projectAddFolder', {
            id: projectId, source: location.source, path: location.path
          })}>{tr('Add this folder', 'Добавить папку')}</Button>}
          {selected.length > 0 && <Button variant="outline" size="sm" disabled={busy} onClick={() => send('projectAddFiles', {
            id: projectId, files: selected.map(item => item.id)
          })}>{tr('Add selected files', 'Добавить файлы')} ({selected.length})</Button>}
        </div> : <Button variant="outline" size="sm" onClick={() => openProject('new')}>{tr('Create project', 'Создать проект')}</Button>}
      </details>}
      {data.fileQuery?.error && <p role="alert" className="muted">{data.fileQuery.error}</p>}
      {data.fileQuery?.pending && (search || listing) && <p role="status" className="muted file-query-status">
        {tr('Reading the index…', 'Читаем индекс…')}</p>}
      {search ? (search.items.length ? <>
        <FileItems items={search.items.map(withSource)} format={format} size={size} selection={selectForPlan} cleanup={mark}
          showAllocated={search.items.some(item => !item.cloud)} {...orderProps} />
        {(search.offset > 0 || search.more) && pager(search.offset / 100, search.more, page => find(page * 100))}
      </> : alone(tr('No results match the search.', 'Совпадений нет. Измените запрос или категорию.'))) :
        atProjectRoot ? <Projects data={data.projects} projectId={projectView} busy={busy} send={send}
          openEntry={openEntry} openAgent={openAgent} marks={data.cleanupMarks} onClose={() => browser.navigate(home)}
          sourceFilter={browser.sourceFilter} roots={roots} format={format} size={size} order={browser.order} setOrder={browser.changeOrder} /> :
        entries.length || listing?.indexed ? <>
          {entries.length > 0
            ? <FileItems items={entries} format={format} size={size} open={open} selection={selectForPlan} cleanup={mark}
              indexedOrder showAllocated={entries.some(item => !item.cloud)} {...orderProps} />
            : alone(tr(inFolder ? 'This folder has no ungrouped items.' : 'There are no ungrouped items for these sources.',
              inFolder ? 'В этой папке нет элементов вне проектов.' : 'У этих источников нет элементов вне проектов.'))}
          {listing && (listing.offset > 0 || listing.more) && pager(listing.offset / 100, listing.more, page => browser.readLocation(location, page * 100))}
        </> : listing ? <div className="actions">
          <p className="muted">{tr('This source has not been indexed.', 'Источник ещё не индексирован.')}</p>
          <Button disabled={busy} onClick={() => send(location.cloud ? 'scanCloud' : 'scan', { ids: [location.source] })}>
            {tr('Index source', 'Индексировать')}
          </Button>
        </div> : alone(busy || data.fileQuery?.pending ? tr('Reading the index…', 'Читаем индекс…') : tr('No indexed files to display.', 'В индексе пока нет файлов.'))}
    </div>;
  }

  if (view === 'health') return <Health data={data} volumes={volumes} busy={busy} send={send} size={size}
    openFile={openEntry} openAgent={openAgent} />;

  const plan = data.currentPlan;
  const manual = plan?.type === 'plan' ? plan : null;
  const agentPlan = plan?.type === 'agentPlan' ? plan : null;
  return <div className="panel-stack plan-body">
    {data.pendingAgent && <Card className="panel-stack" role="status">
      <h3>{data.pendingAgent.mode === 'space' ? tr('Cleanup plan', 'План очистки') : tr('Reorganization plan', 'План реорганизации')}</h3>
      <p>{tr('Waiting for the agent’s draft', 'Ожидаем черновик агента')} · {data.pendingAgent.client === 'codex' ? 'Codex' : 'Claude Code'}</p>
    </Card>}
    {!plan && !data.pendingAgent && !selected.length && <Card className="project-empty">
      <h3>{tr('No current plan', 'Нет текущего плана')}</h3>
      <Button variant="outline" onClick={() => openAgent()}><Sparkles size={15} aria-hidden="true" />{tr('Request reorganization', 'Запросить реорганизацию')}</Button>
    </Card>}
    {agentPlan && <AgentPanel folders={data.agentFolders} plan={agentPlan} busy={busy} send={send} size={size} />}
    {selected.length > 0 && <>
      <Card><h3>{tr('Selected files', 'Выбранные файлы')} ({selected.length})</h3>
        <ul className="placement-selection">{selected.map(item => <li key={item.id}>
          <span>{item.path} · {size(item.size)}</span>
          <Button variant="ghost" size="sm" onClick={() => update(setSelected, item)}>{tr('Remove', 'Исключить')}</Button>
        </li>)}</ul>
      </Card>
      <form className="workspace-form" onSubmit={event => {
        event.preventDefault();
        send('plan', { ids: selected.map(item => item.id), reserve: Number(reserve), offline });
      }}>
        <label>{tr('Storage reserve, GiB', 'Резерв на хранилище, ГиБ')}<input className="agdv-input" type="number" required min="0" max="1024" value={reserve} onChange={event => setReserve(event.target.value)} /></label>
        <label className="inline-check"><input type="checkbox" checked={offline} onChange={event => setOffline(event.target.checked)} />{tr('Keep available offline', 'Сохранить доступ без сети')}</label>
        <Button type="submit" disabled={busy}>{tr('Calculate manual placement', 'Рассчитать перенос вручную')}</Button>
      </form>
    </>}
    {manual && <Card>
      <div className="section-heading"><h3>{tr('Manual placement', 'Перенос вручную')}</h3>
        <Button variant="outline" disabled={busy || !manual.items.some(item => item.destinationPath)}
          onClick={() => send('checkPlan', { id: manual.id })}>{tr('Verify moves', 'Проверить выполнение')}</Button>
      </div>
      <dl className="plan-metadata"><div><dt>{tr('Origin', 'Источник')}</dt><dd>{tr('Selected in Files', 'Выбрано в «Файлах»')}</dd></div>
        <div><dt>{tr('Scope', 'Область')}</dt><dd>{number(manual.items.length)} {tr('files', 'файлов')}</dd></div>
        <div><dt>{tr('Status', 'Статус')}</dt><dd><Badge tone={manual.started ? 'active' : 'muted'}>
          {manual.started ? tr('In progress', 'В работе') : tr('Draft', 'Черновик')}
        </Badge></dd></div>
        {manual.checkedAt && <div><dt>{tr('Verified', 'Проверено')}</dt><dd>
          {manual.items.filter(item => item.completed).length}/{manual.items.length} · {date(manual.checkedAt)}
        </dd></div>}</dl>
      {manual.staleCloudQuota && <p className="muted">{tr('Refresh quotas in Connections to include cloud storage.', 'Обновите квоты в разделе «Подключения», чтобы учесть облака.')}</p>}
      <ul className="placement-selection">{manual.items.map((item, index) => <li key={index}>
        <div className="plan-file"><strong>{item.path}</strong><p>{item.destinationPath ? tr('Destination: ', 'Куда: ') + item.destinationPath : tr('No destination', 'Место не выбрано')}</p>
          <p className="muted">{item.reason}</p>
          {item.destinationPath && <label className="inline-check"><input type="checkbox" disabled checked={!!item.completed} readOnly />{item.check || tr('Move has yet to be verified', 'Выполнение ещё не проверено')}</label>}
        </div>
        {item.destination && <div><p>{tr('Space remaining', 'Остаток')} {size(item.remaining)}</p>{item.localGain != null && <p>{tr('Space freed on source', 'На исходном диске до')} {size(item.localGain)}</p>}</div>}
      </li>)}</ul>
    </Card>}
  </div>;
}
