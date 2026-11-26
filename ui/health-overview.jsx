import React, { useEffect, useRef, useState } from 'react';
import { CopyCheck, File, Folder, Gamepad2, Minus, X } from 'lucide-react';
import { CleanupMark } from './cleanup.jsx';
import { useLocale } from './locale.jsx';

const { Badge, Button, IconButton } = window.AGDV;
const categoryNames = {
  apps: 'Applications', games: 'Games', dev: 'Development', photos: 'Photos', videos: 'Video', docs: 'Documents',
  music: 'Music', system: 'System data', caches: 'Caches', trash: 'Recycle Bin', other: 'Uncategorized'
};
const aiCategories = ['ai-agents', 'ai-models'];
const amount = item => item.allocated ?? item.size;
const cellPitch = 10;

function Spark({ value, maximum, series }) {
  const lit = value > 0 && maximum > 0 ? Math.min(16, Math.max(1, Math.round(value / maximum * 16))) : 0;
  return <span className="ho-mini" aria-hidden="true" style={{ '--c': series }}>
    {Array.from({ length: 16 }, (_, index) => <b key={index} data-lit={index < lit || undefined} />)}
  </span>;
}

function ObjectTable({ rows, selected, busy, send, size, marks, openObject }) {
  const { tr, language, number, date } = useLocale();
  const percent = (value, sum) => sum > 0 ? number(value / sum, { style: 'percent', maximumFractionDigits: 1 }) : '—';
  const aiOwner = name => name === 'Custom folder' ? tr('Custom folder', 'Выбранная папка')
    : name === 'Shared project skills' ? tr('Shared project skills', 'Общие навыки проектов') : name;
  const verdicts = {
    junk: [tr('Junk', 'Мусор'), 'success'], unused: [tr('Unused', 'Не нужен'), 'active'],
    system: [tr('System', 'Система'), 'muted'], managed: [tr('Managed', 'Управляемое'), 'muted'], yours: [tr('Yours', 'Своё'), 'muted']
  };
  const age = timestamp => {
    if (!timestamp) return '—';
    const days = Math.max(0, Math.floor((Date.now() - new Date(timestamp).getTime()) / 86400000));
    if (!Number.isFinite(days)) return '—';
    if (days === 0) return tr('Today', 'Сегодня');
    const value = days >= 365 ? Math.floor(days / 365) : days >= 30 ? Math.floor(days / 30) : days;
    const unit = days >= 365 ? 'year' : days >= 30 ? 'month' : 'day';
    return number(value, { style: 'unit', unit, unitDisplay: 'narrow' });
  };
  return <table className="ho-object-table">
    <thead><tr><th scope="col">{tr('Object', 'Объект')}</th><th scope="col" className="ho-verdict">{tr('Verdict', 'Вердикт')}</th>
      <th scope="col" className="ho-amount">{tr('Size', 'Размер')}</th><th scope="col" className="ho-share-col">%</th>
      <th scope="col" className="ho-age-col">{tr('Modified', 'Изменён')}</th>
      <th scope="col" className="ho-mark-col"><span className="visually-hidden">{tr('Cleanup mark', 'Пометка для очистки')}</span></th>
    </tr></thead>
    <tbody>{rows.map(item => {
      const Glyph = item.installation && item.category === 'games' ? Gamepad2 : item.directory ? Folder : File;
      const itemAmount = amount(item);
      const [label, tone] = verdicts[item.verdict] ?? verdicts.yours;
      const reason = language === 'ru' ? item.reason : item.reasonEnglish;
      const verdictDetail = [item.verdict !== 'yours' && reason, item.aiOwner && aiOwner(item.aiOwner)]
        .filter(Boolean).join(' · ');
      return <tr key={item.source + item.path}>
        <td><div className="ho-obj"><Glyph size={15} aria-hidden="true" /><div>
          <button type="button" className="name-link" title={item.name} disabled={busy}
            onClick={() => openObject(item)}>{item.name}</button>
          <small title={(item.locations ?? []).map(location => location.path).join("\n") || item.path}>{item.locations?.length > 1 ? item.source + ' · ' + tr(item.locations.length + ' locations', 'Расположений: ' + item.locations.length) : item.path}</small>
          {item.installationEvidence && <small title={item.installationEvidence.manifest || undefined}>
            {['download-incomplete', 'launcher-incomplete'].includes(item.installationEvidence.launcherState) ? tr('Incomplete download or installation', 'Загрузка или установка не завершена')
              : item.installationEvidence.launcherState === 'pending-download-data' ? tr('Pending download data', 'Данные незавершённой загрузки')
              : item.installationEvidence.launcherState === 'launcher-recorded' ? tr('Launcher record', 'Запись лаунчера') : tr('Recognized game data', 'Распознаны данные игры')}
            {' · '}{tr('Integrity unverified', 'Целостность не проверена')}
            {item.installationEvidence.indexPartial && ' · ' + tr('Partial index', 'Неполный индекс')}
          </small>}
          <div className="ho-compact-meta">
            <span className="ho-compact-verdict"><Badge tone={tone} title={verdictDetail || undefined}>{label}</Badge></span>
            <small>{itemAmount == null ? '—' : percent(itemAmount, selected.size)} · {item.managed ? '—' : age(item.modified)}</small>
          </div>
        </div></div></td>
        <td className="ho-verdict"><Badge tone={tone} title={verdictDetail || undefined}>{label}</Badge></td>
        <td className="ho-amount ho-num">{size(itemAmount)}</td>
        <td className="ho-share-col"><span className="ho-item-share">
          <Spark value={itemAmount ?? 0} maximum={selected.size} series={selected.color} />
          <span className="ho-pct">{itemAmount == null ? '—' : percent(itemAmount, selected.size)}</span></span></td>
        <td className="ho-age-col ho-age" title={item.managed ? tr('Package file timestamp; not installation or last use: ', 'Дата файла из пакета; не дата установки или использования: ') + date(item.modified, { dateStyle: 'long' }) : tr('Time since last modification', 'Время с последнего изменения')}>{item.managed ? '—' : age(item.modified)}</td>
        <td className="ho-mark-col">{['system', 'managed'].includes(item.verdict) || item.cloud || selected.id === 'trash' || item.locations?.length > 1
          ? <span title={item.locations?.length > 1 ? tr('Open locations to select a specific path', 'Откройте расположения и выберите путь') : tr('View only', 'Только просмотр')}><Minus size={15} aria-hidden="true" /></span>
          : <CleanupMark entry={{ source: item.source, path: item.path, directory: item.locations?.[0]?.directory ?? (item.installation || item.directory || false) }}
            marks={marks} busy={busy} send={send} />}</td>
      </tr>;
    })}</tbody>
  </table>;
}

function Meter({ segments, total, selected, choose, size }) {
  const { tr } = useLocale();
  const meter = useRef(null);
  const [width, setWidth] = useState(0);
  const hasCapacity = total > 0;
  useEffect(() => {
    if (!hasCapacity) return;
    const observer = new ResizeObserver(([entry]) => setWidth(entry.contentRect.width));
    observer.observe(meter.current);
    return () => observer.disconnect();
  }, [hasCapacity]);
  if (!hasCapacity) return <p className="ho-empty">{tr('Capacity is unavailable for this source.', 'Ёмкость источника неизвестна.')}</p>;
  const columns = Math.floor(width / cellPitch);
  const minimum = columns >= segments.length ? 1 : 0;
  let bytes = 0;
  let placed = 0;
  return <div ref={meter} className="ho-meter" role="group" aria-label={tr('Storage composition', 'Состав хранилища')}>
    {segments.map((item, index) => {
      bytes += item.chartBytes ?? item.measured;
      const boundary = Math.round(bytes / total * columns);
      const remaining = segments.length - index - 1;
      const end = Math.min(columns - remaining * minimum, Math.max(placed + minimum, boundary));
      const count = end - placed;
      placed = end;
      if (count <= 0) return null;
      const label = item.name + ' · ' + size(item.measured);
      const style = { '--c': item.series || item.color };
      const cells = Array.from({ length: count }, (_, col) =>
        <span className="ho-meter-column" aria-hidden="true" key={col}>
          {Array.from({ length: 7 }, (_, row) => <i key={row} style={{ opacity: item.series ? 1 : [1, .72, .84, .47][(col * 7 + row * 5) % 4] }} />)}
        </span>);
      return <button key={item.id} type="button" className="ho-segment" style={style} title={label} aria-label={label}
        aria-pressed={item.id === selected} onClick={() => choose(item.id)}>{cells}</button>;
    })}
  </div>;
}

export default function HealthOverview({ health, healthPending, healthError, volumes = [], connections, duplicates, indexes = [],
  busy, send, size, marks, openFile }) {
  const { tr, number } = useLocale();
  const [sourceId, setSource] = useState('');
  const [selection, setSelection] = useState('dev');
  const [junkOnly, setJunkOnly] = useState(false);
  const [locations, setLocations] = useState(null);
  const locationsDialog = useRef(null);
  const [keep, setKeep] = useState({});

  const cloud = (connections?.entries ?? []).filter(item => item.backend !== 'union');
  for (const quota of health?.cloudQuotas ?? []) {
    const position = cloud.findIndex(item => item.id === quota.id);
    if (position < 0) cloud.push(quota);
    else if (cloud[position].total == null) cloud[position] = { ...cloud[position], ...quota };
  }
  for (const index of indexes) {
    if (index.cloud && !cloud.some(item => item.id === index.id))
      cloud.push({ id: index.id, name: index.name, quotaKind: 1 });
  }
  const drives = [...volumes, ...cloud];
  const drive = drives.find(item => item.id === sourceId);
  const source = drive?.id || '';
  const quotaDrives = (drive ? [drive] : [...volumes, ...cloud.filter(item =>
    item.backend && cloud.filter(peer => peer.backend === item.backend).length === 1)])
    .filter(item => item.total > 0 && (item.used != null || item.free != null));
  const capacityPartial = !source && quotaDrives.length < drives.length;
  const raw = (health?.bySource ?? []).filter(item => !source || source === item.source);
  const measuredBySource = new Map();
  for (const part of raw) measuredBySource.set(part.source, (measuredBySource.get(part.source) ?? 0) + part.measured);
  const usage = quotaDrives.map(item => {
    const used = Math.max(0, Math.min(item.total, item.free == null ? item.used : item.total - item.free));
    const measured = measuredBySource.get(item.id) ?? 0;
    return { id: item.id, name: item.name, used, measured, outsideCategories: Math.max(0, used - measured),
      scale: measured > used ? used / measured : 1 };
  });
  const total = quotaDrives.reduce((sum, item) => sum + item.total, 0);
  const used = usage.reduce((sum, item) => sum + item.used, 0);
  const chartScales = new Map(usage.map(item => [item.id, item.scale]));
  const chartNotes = [
    capacityPartial && tr('Incomplete capacity total', 'Учтены не все хранилища'),
    usage.some(item => item.scale < 1) && tr('Chart proportions are scaled to reported usage where indexed allocation is higher.',
      'Если в индексе больше данных, чем занято по отчёту источника, пропорции графика приведены к отчёту.')
  ].filter(Boolean).join('\n');
  const categories = health?.categories ?? [];
  const categoryIds = new Set(categories.map(category => category.id));
  const definitions = [
    ...categories.flatMap(category => category.id === 'ai-agents' ? [{ ...category, id: 'ai', name: 'Инструменты и модели ИИ' }]
      : category.id === 'ai-models' ? [] : [category]),
    { id: 'other', name: 'Без категории', color: 'var(--text-faint)' }
  ];
  const list = definitions.map(category => {
    const parts = raw.filter(item => category.id === 'ai' ? aiCategories.includes(item.category)
      : category.id === 'other' ? !categoryIds.has(item.category) : category.id === item.category);
    return { ...category, name: category.id === 'ai' ? tr('AI Tools & Models', category.name) : tr(categoryNames[category.id] ?? category.name, category.name),
      size: parts.reduce((sum, part) => sum + (category.id === 'ai' ? part.measured : part.size), 0),
      files: parts.reduce((sum, part) => sum + part.files, 0),
      measured: parts.reduce((sum, part) => sum + (chartScales.has(part.source) ? part.measured : 0), 0),
      chartBytes: parts.reduce((sum, part) => sum + part.measured * (chartScales.get(part.source) ?? 0), 0) };
  });
  const shown = list.filter(item => item.size > 0 || (item.id === 'ai' && item.files > 0) || item.id === 'trash' || item.id === 'caches');
  const outsideCategories = health ? usage.filter(item => item.outsideCategories > 0) : [];
  const outsideBytes = outsideCategories.reduce((sum, item) => sum + item.outsideCategories, 0);
  const outsideSegment = {
    id: 'unmeasured', name: tr('Unaccounted used space', 'Неучтённое занятое место'),
    size: outsideBytes, measured: outsideBytes, series: 'var(--line-control)',
    description: tr('Reported usage minus measured space. This difference has no indexed file paths.',
      'Разница между занятым местом по данным хранилища и результатом измерения. Для этой разницы в индексе нет путей к файлам.')
  };
  const capacitySegments = [outsideSegment, {
    id: 'free', name: tr('Free space', 'Свободное место'),
    measured: Math.max(0, total - used), series: 'var(--dot-on-surface)',
    description: tr('Available capacity reported by the selected storage.', 'Доступное место по данным выбранных хранилищ.')
  }].filter(item => total > 0 && item.measured > 0);
  const legend = outsideBytes > 0 ? [...shown, outsideSegment] : shown;
  const selectedCapacity = capacitySegments.find(item => item.id === selection);
  const selected = shown.find(item => item.id === selection) ?? shown[0];
  const inDuplicates = selection === 'duplicates';
  const inCategory = !inDuplicates && !selectedCapacity;
  const choose = id => { setSelection(id); setJunkOnly(false); };
  const recycle = (health?.recycle ?? []).filter(item => !source || item.source === source);
  const recycleUnknown = recycle.some(item => !item.known);
  const percent = (value, sum) => sum > 0 ? number(value / sum, { style: 'percent', maximumFractionDigits: 1 }) : '—';
  const inAi = selected?.id === 'ai';
  const objects = inAi ? aiCategories.flatMap(id => health?.objects?.[id] ?? [])
    .sort((first, second) => (second.allocated ?? 0) - (first.allocated ?? 0)) : (health?.objects?.[selected?.id] ?? []);
  const rows = objects.filter(row => (!source || row.source === source) &&
    (!junkOnly || row.verdict === 'junk' || row.verdict === 'unused'));
  const openObject = item => {
    if (item.locations?.length > 1) {
      setLocations(item);
      locationsDialog.current.showModal();
      return;
    }
    locationsDialog.current.close();
    const location = item.locations?.[0] ?? item;
    openFile({ source: item.source, path: location.path, directory: location.directory || item.installation || false });
  };
  const groupCount = duplicates?.total ?? health?.duplicates?.groups;
  return <div className="ho">
      <div className="ho-top">
        <div className="ho-vols" role="group" aria-label={tr('Storage sources', 'Источники хранения')}>
          <button type="button" className="ho-vol" aria-pressed={!source} onClick={() => { setSource(''); setJunkOnly(false); }}>
            {tr('All storage', 'Все хранилища')}
          </button>
          {drives.map(item => <button key={item.id} type="button" className="ho-vol" aria-pressed={source === item.id}
            onClick={() => { setSource(item.id); setJunkOnly(false); }}>
            {item.name}
          </button>)}
        </div>
        <div className="ho-totals">
          {total > 0 && <span title={chartNotes || undefined}>
            <b>{size(used)}</b> {tr('used', 'занято')} · <b>{size(Math.max(0, total - used))}</b> {tr('free', 'свободно')}</span>}
          {!total && drive?.quotaKind === 1 && drive.free != null && <span><b>{size(drive.free)}</b> {tr('free', 'свободно')}</span>}
        </div>
      </div>
      {health && <div className="ho-graph"><Meter segments={[...shown.filter(item => item.chartBytes > 0), ...capacitySegments]}
        total={total} selected={inDuplicates ? '' : selectedCapacity?.id ?? selected?.id}
        choose={choose} size={size} /></div>}
      <div className="ho-columns">
        <aside className="ho-category-pane" aria-label={tr('Categories', 'Категории')}>
          <div className="ho-legend-head"><span>{tr('Categories', 'Категории')}</span><span>{tr('Share', 'Доля')}</span></div>
          <div className="ho-legend">
            {legend.map(item => <button key={item.id} type="button" className="ho-cat"
              aria-pressed={!inDuplicates && item.id === (selectedCapacity ?? selected)?.id}
              onClick={() => choose(item.id)} style={{ '--c': item.series || item.color }}>
              <i /><span className="ho-name">{item.name}</span>
              <span className="ho-size">{item.id === 'trash' && recycleUnknown ? '≥ ' : ''}{size(item.size)}</span>
              <span className="ho-pct">{percent(item.chartBytes ?? item.measured, total)}</span>
            </button>)}
            <button type="button" className="ho-cat ho-dup" aria-pressed={inDuplicates}
              onClick={() => choose('duplicates')}><CopyCheck size={12} aria-hidden="true" />
              <span className="ho-name">{tr('Duplicates', 'Дубликаты')}</span><span className="ho-size">{groupCount ?? '—'}</span>
            </button>
          </div>
        </aside>
        <section className="ho-pane" aria-labelledby="health-objects-title">
          <div className="ho-pane-head">
            <h2 id="health-objects-title">{inDuplicates ? tr('Duplicates', 'Дубликаты') : selectedCapacity?.name ?? selected?.name ?? tr('Storage details', 'Состав хранилищ')}</h2>
            {inCategory && selected && <Button size="sm" variant={junkOnly ? 'secondary' : 'ghost'} aria-pressed={junkOnly}
              onClick={() => setJunkOnly(!junkOnly)}>{tr('Junk & unused', 'Мусор и ненужное')}</Button>}
          </div>
          <div className="ho-object-scroll" tabIndex={0} aria-labelledby="health-objects-title">
            {health && (healthPending || healthError || health.stale) && <p className="ho-empty" role="status">{healthError ||
              tr('Updating category details from the index…', 'Обновляем категории по индексу…')}</p>}
            {inDuplicates ? <DuplicateGroups duplicates={duplicates} busy={busy} send={send} keep={keep} setKeep={setKeep} size={size} /> :
              selectedCapacity ? <div className="ho-empty">
                <p>{selectedCapacity.description}</p>
                {selectedCapacity === outsideSegment && <div className="table-scroll"><table>
                  <thead><tr>
                    <th scope="col">{tr('Source', 'Источник')}</th>
                    <th scope="col" className="numeric">{tr('Reported used', 'Занято по отчёту')}</th>
                    <th scope="col" className="numeric">{tr('Measured', 'Измерено')}</th>
                    <th scope="col" className="numeric">{tr('Difference', 'Разница')}</th>
                  </tr></thead>
                  <tbody>{outsideCategories.map(item => <tr key={item.id}>
                    <th scope="row">{item.name}</th><td className="numeric">{size(item.used)}</td>
                    <td className="numeric">{size(item.measured)}</td><td className="numeric">{size(item.outsideCategories)}</td>
                  </tr>)}</tbody>
                </table></div>}
              </div> :
              !health ? <p className="ho-empty" role="status">{healthError || (healthPending || indexes.length
                ? tr('Preparing category details from the index…', 'Готовим категории по индексу…')
                : tr('Scan a storage source to populate the summary.', 'Просканируйте источник, чтобы заполнить сводку.'))}</p> :
              selected?.id === 'trash' && recycleUnknown && !selected.size
                ? <p className="ho-empty">{tr('Windows could not measure the Recycle Bin on every selected drive.', 'Windows не удалось измерить корзину на всех выбранных дисках.')}</p>
                : rows.length === 0
                  ? <p className="ho-empty">{junkOnly ? tr('The largest objects shown include no junk or unused items.', 'Среди показанных крупных объектов нет мусора и ненужных элементов.') :
                    selected?.id === 'trash' && selected.size > 0
                      ? tr('Windows reported occupied space. Individual Recycle Bin entries were not indexed.', 'Windows сообщила о занятом месте. Отдельные объекты корзины не индексировались.')
                      : tr('No indexed objects in this category.', 'В категории нет объектов индекса.')}</p>
                  : <ObjectTable rows={rows} selected={selected} busy={busy} send={send} size={size} marks={marks} openObject={openObject} />}
          </div>
        </section>
      </div>
      <dialog className="tool-dialog" ref={locationsDialog} aria-labelledby="object-locations-title" onClose={() => setLocations(null)}>
        <div className="dialog-heading"><h2 id="object-locations-title">{locations?.name}</h2>
          <IconButton label={tr('Close', 'Закрыть')} onClick={() => locationsDialog.current.close()}><X size={16} /></IconButton>
        </div>
        {locations && <div className="table-scroll"><ObjectTable rows={locations.locations.map(location => ({
          ...locations, ...location, name: location.path.split(/[\\\\/]/).filter(Boolean).at(-1) ?? location.path, locations: null
        }))} selected={{ id: locations.category, size: amount(locations), color: selected?.color }}
          busy={busy} send={send} size={size} marks={marks} openObject={openObject} /></div>}
      </dialog>
  </div>;
}

export function DuplicateGroups({ duplicates, busy, send, keep, setKeep, size }) {
  const { tr, number } = useLocale();
  if (!duplicates) return <div className="ho-dups">
    <p className="ho-empty">{tr('Run a duplicate check to compare content.', 'Проверьте дубликаты, чтобы сравнить содержимое.')}</p>
    <Button variant="outline" size="sm" disabled={busy} onClick={() => send('duplicates')}>{tr('Check duplicates', 'Проверить дубликаты')}</Button>
  </div>;
  const groups = duplicates.groups ?? [];
  if (!groups.length) return <p className="ho-empty">{tr('No confirmed duplicates found.', 'Подтверждённых дубликатов не найдено.')}</p>;
  return <div className="ho-dups" data-archived={!!duplicates.archived || undefined}>
    {groups.map(group => {
      const key = group.evidence + group.files[0]?.id;
      const can = group.localExact && !duplicates.archived;
      return <div className="ho-dup-group" key={key}>
        <div className="ho-dup-head">
          <b>{tr(number(group.files.length) + ' copies', 'Копий: ' + number(group.files.length))} · {size(group.size)}</b>
          <span>{group.localExact ? tr('Local SHA-256', 'SHA-256 локальных файлов') : group.evidence}</span>
        </div>
        {group.files.map(file => <div className="ho-dup-row" key={file.id}>
          {!duplicates.archived && <input type="radio" name={'ho-keep-' + key} aria-label={tr('Keep ', 'Оставить ') + file.path}
            checked={keep[key] === file.id} disabled={!can || busy} onChange={() => setKeep(old => ({ ...old, [key]: file.id }))} />}
          <div className="ho-dup-file"><span title={file.path}>{file.path}</span>
            <small>{file.cloud ? tr('Cloud', 'Облако') + ' · ' + file.source : tr('Local file', 'Локальный файл')}</small></div>
          <span className="ho-num">{size(file.size)}</span>
          {can && !file.installation && keep[key] != null && keep[key] !== file.id
            ? <Button variant="outline" size="sm" disabled={busy} onClick={() => send('recycle', { id: file.id, keep: keep[key] })}>
                {tr('Move to Recycle Bin', 'В корзину')}</Button>
            : !duplicates.archived && <span className="ho-pct">{keep[key] === file.id ? tr('Keep', 'Оставить') : ''}</span>}
        </div>)}
      </div>;
    })}
    {duplicates.total > 20 && <div className="ho-dup-pager">
      <Button variant="outline" size="sm" disabled={busy || duplicates.page === 0}
        onClick={() => send('duplicatePage', { page: duplicates.page - 1 })}>{tr('Back', 'Назад')}</Button>
      <span>{tr('Page', 'Страница')} {(duplicates.page ?? 0) + 1}</span>
      <Button variant="outline" size="sm" disabled={busy || (duplicates.page + 1) * 20 >= duplicates.total}
        onClick={() => send('duplicatePage', { page: duplicates.page + 1 })}>{tr('Next', 'Далее')}</Button>
    </div>}
  </div>;
}
