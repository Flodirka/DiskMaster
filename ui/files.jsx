import React, { useEffect, useState } from 'react';
import { ArrowDown, ArrowLeft, ArrowRight, ArrowUp, ChevronRight, Cloud, File, Folder, FolderKanban, HardDrive, Home, LayoutGrid, List, Table2 } from 'lucide-react';
import { fileKind, useLocale } from './locale.jsx';

const { Button, Card, IconButton } = window.AGDV;
const Icon = ({ glyph: Glyph }) => <Glyph size={16} strokeWidth={2} aria-hidden="true" />;
export const home = { source: '', root: '', path: '', cloud: false };

export function ancestors(location) {
  if (!location.source) return [];
  const separator = location.cloud ? '/' : '\\';
  const parts = location.path.slice(location.root.length).split(separator).filter(Boolean);
  const crumbs = [{ ...location, path: location.root, label: location.root }];
  let path = location.root;
  for (const name of parts) {
    path += name + separator;
    crumbs.push({ ...location, path, label: name });
  }
  return crumbs;
}

export function parseAddress(address, roots) {
  const value = address.trim();
  if (!value || value === 'All sources' || value === 'Все источники') return home;
  const root = roots.find(item => item.cloud ? value.startsWith(item.root)
    : value.replaceAll('/', '\\').toUpperCase().startsWith(item.root.toUpperCase())
      || value.toUpperCase() + '\\' === item.root.toUpperCase());
  if (!root) return null;
  const separator = root.cloud ? '/' : '\\';
  const parts = (root.cloud ? value : value.replaceAll('/', '\\')).slice(root.root.length).split(separator);
  if (parts.some(part => part === '.' || part === '..')) return null;
  const tail = parts.filter(Boolean).join(separator);
  return { ...root, path: root.root + (tail ? tail + separator : '') };
}

export function FileTree({ roots, selected, filter, busy }) {
  const { tr } = useLocale();
  const filterButton = (id, icon, label) => <Button variant={selected === id ? 'secondary' : 'ghost'}
    aria-pressed={selected === id} disabled={busy} onClick={() => filter(id)}>
    <Icon glyph={icon} /><span>{label}</span>
  </Button>;
  return <nav className="source-tree" aria-label={tr('Source filters', 'Фильтры источников')}>
    {filterButton('', Home, tr('All sources', 'Все источники'))}
    {[[false, tr('Local storage', 'Локальные диски')], [true, tr('Cloud connections', 'Облачные подключения')]].map(([cloud, label]) => {
      const items = roots.filter(root => root.cloud === cloud);
      return items.length > 0 && <div key={label}><div className="tree-label">{label}</div>
        <ul>{items.map(root => <li key={root.source}>{filterButton(root.source, cloud ? Cloud : HardDrive, root.root)}</li>)}</ul></div>;
    })}
  </nav>;
}

export function FileAddress({ location, roots, navigate, history, busy, projectName }) {
  const { tr } = useLocale();
  const [editing, setEditing] = useState(false);
  const [address, setAddress] = useState('');
  const [error, setError] = useState(false);
  const parts = ancestors(location);
  const projectRoot = location.projectId ? { ...home, projectId: location.projectId } : null;
  const projectStart = location.projectPath ? parts.findIndex(part => part.path === location.projectPath) : -1;
  const trail = projectStart >= 0 ? parts.slice(projectStart) : parts;
  const atRoot = !projectRoot && !trail.length;
  useEffect(() => { setAddress(location.path); setError(false); setEditing(false); }, [location.path, location.projectId]);
  useEffect(() => {
    const shortcut = event => {
      if (!busy && !document.querySelector('dialog[open]') && event.altKey && event.code === 'KeyD') {
        event.preventDefault();
        setEditing(true);
      }
    };
    window.addEventListener('keydown', shortcut);
    return () => window.removeEventListener('keydown', shortcut);
  }, [busy]);
  if (atRoot && !editing && !history.back && !history.forward) return null;
  return <div className="file-address">
    <div className="address-buttons">
      <IconButton label={tr('Back', 'Назад')} disabled={busy || !history.back} onClick={() => history.go(-1)}><Icon glyph={ArrowLeft} /></IconButton>
      <IconButton label={tr('Forward', 'Вперёд')} disabled={busy || !history.forward} onClick={() => history.go(1)}><Icon glyph={ArrowRight} /></IconButton>
      {!atRoot && <IconButton label={tr('Up one level', 'На уровень выше')} disabled={busy}
        onClick={() => navigate(trail.at(-2) || (trail.length ? projectRoot : null) || home)}><Icon glyph={ArrowUp} /></IconButton>}
    </div>
    {editing ? <form className="address-input" onSubmit={event => {
      event.preventDefault();
      const next = parseAddress(address, roots);
      if (!next) { setError(true); return; }
      navigate({ ...next, original: !!next.source });
      setEditing(false);
    }}><input autoFocus className="agdv-input" name="path" autoComplete="off" spellCheck={false}
      aria-label={tr('Folder address', 'Адрес папки')} aria-invalid={error} value={address}
      onChange={event => { setAddress(event.target.value); setError(false); }}
      onKeyDown={event => { if (event.key === 'Escape') setEditing(false); }} />
      {error && <span role="alert">{tr('Enter a path starting with a drive letter or connection name.', 'Введите путь с буквой диска или именем подключения.')}</span>}
    </form> : !atRoot && <div className="breadcrumbs" aria-label={tr('Current folder', 'Текущая папка')}>
      <Button variant="ghost" size="sm" onClick={() => navigate(home)} disabled={busy}>{tr('All sources', 'Все источники')}</Button>
      {projectRoot && <><Icon glyph={ChevronRight} />{trail.length
        ? <Button variant="ghost" size="sm" disabled={busy} onClick={() => navigate(projectRoot)}>{projectName}</Button>
        : <strong aria-current="location">{projectName || tr('New project', 'Новый проект')}</strong>}</>}
      {trail.map((part, index) => <React.Fragment key={part.path}><Icon glyph={ChevronRight} />
        {index === trail.length - 1 ? <strong aria-current="location" title={part.path}>{part.label}</strong>
          : <Button variant="ghost" size="sm" title={part.path} disabled={busy} onClick={() => navigate(part)}>{part.label}</Button>}
      </React.Fragment>)}
    </div>}
  </div>;
}

export function FileViews({ format, setFormat }) {
  const { tr } = useLocale();
  return <div className="view-selector" role="group" aria-label={tr('File views', 'Виды файлов')}>
    {[['table', tr('Table', 'Таблица'), Table2], ['list', tr('List', 'Список'), List], ['tiles', tr('Grid', 'Плитки'), LayoutGrid]].map(([key, label, icon]) =>
      <IconButton key={key} label={label} variant={format === key ? 'secondary' : 'ghost'} aria-pressed={format === key}
        onClick={() => setFormat(key)}><Icon glyph={icon} /></IconButton>)}
  </div>;
}

export function FileItems({ items, format, size, open, selection, cleanup, order, setOrder, showAllocated = false, indexedOrder = false }) {
  const { language, locale, tr, date, number } = useLocale();
  const rows = indexedOrder ? items : [...items].sort((a, b) => {
    if (!!a.projectId !== !!b.projectId) return a.projectId ? -1 : 1;
    if (!!a.directory !== !!b.directory) return a.directory ? -1 : 1;
    const x = a[order.key], y = b[order.key];
    if (x == null) return y == null ? 0 : 1;
    if (y == null) return -1;
    const result = typeof x === 'number' ? x - y : String(x).localeCompare(String(y), locale, { numeric: true });
    return order.down ? -result : result;
  });
  const glyph = row => row.projectId ? FolderKanban : row.directory ? Folder : File;
  const name = (row, withIcon = true) => {
    const content = <>{withIcon && <Icon glyph={glyph(row)} />}<span>{row.name}</span></>;
    return row.directory && open
      ? <Button variant="ghost" size="sm" className="browse-entry" title={row.name} onClick={() => open(row)}>{content}</Button>
      : <span className="browse-entry" title={row.name}>{content}</span>;
  };
  const location = row => row.projectId ? tr('Project', 'Проект') : row.path;
  const type = row => row.projectId ? tr('Project', 'Проект') : fileKind(row.kind || (row.directory ? 'Папка' : 'Файл'), language);
  const amount = (row, key) => row.directory && row.files == null ? '—'
    : (row.partial && row[key] != null ? '≥ ' : '') + size(row[key]);
  const fileCount = row => row.directory && row.files != null
    ? <span className="folder-count">{tr(`${number(row.files)} files`, `Файлов: ${number(row.files)}`)}</span> : null;
  const keyFor = (row, index) => row.projectId || row.id || (row.storageId ?? '') + row.path + index;
  const header = (key, label, className) => <th scope="col" className={className} aria-sort={order.key === key ? order.down ? 'descending' : 'ascending' : undefined}>
    <Button variant="ghost" size="sm" onClick={() => setOrder({ key, down: order.key === key ? !order.down : key !== 'name' })}>
      {label}{order.key === key && <Icon glyph={order.down ? ArrowDown : ArrowUp} />}
    </Button>
  </th>;
  if (format !== 'table') return <ul className={'file-items ' + format}>{rows.map((row, index) =>
    <li key={keyFor(row, index)}>
      {format === 'tiles' ? <div className="tile-info">
        <Icon glyph={glyph(row)} />
        <div className="entry-location">
          {name(row, false)}
          <small title={row.path}>{[row.sourceName, !row.projectId && row.size != null && amount(row, 'size')].filter(Boolean).join(' · ')}</small>
        </div>
      </div> : <>
        <div className="entry-location">{name(row)}<small className="location-path" title={location(row)}>{location(row)}</small></div>
        <div className="file-item-meta muted">
          {row.sourceName && <span title={row.sourceName}>{row.sourceName}</span>}
          <span title={type(row)}>{type(row)}</span><span>{amount(row, 'size')}</span>
          {showAllocated && row.allocated != null && <span title={tr(`On disk ${amount(row, 'allocated')}`, `На диске ${amount(row, 'allocated')}`)}>
            {tr(`On disk ${amount(row, 'allocated')}`, `На диске ${amount(row, 'allocated')}`)}
          </span>}
          {fileCount(row)}
        </div>
      </>}
      {(selection || cleanup) && <div className="file-item-actions">{selection?.(row)}{cleanup?.(row)}</div>}
    </li>)}</ul>;
  return <Card padding="0" className="table-scroll"><table className="browse-table">
    <thead><tr>{selection && <th scope="col" className="plan-column"><span className="visually-hidden">{tr('Selection', 'Выбор')}</span></th>}
      {header('name', tr('Name', 'Имя'), 'name-column')}<th scope="col" className="source-column">{tr('Source', 'Источник')}</th>
      {header('size', tr('Size', 'Размер'), 'size-column')}{showAllocated && header('allocated', tr('On disk', 'На диске'), 'allocated-column')}
      {header('modified', tr('Modified', 'Изменён'), 'modified-column')}
      {cleanup && <th scope="col" className="cleanup-column"><span className="visually-hidden">{tr('Cleanup mark', 'Пометка для очистки')}</span></th>}</tr></thead>
    <tbody>{rows.map((row, index) => <tr key={keyFor(row, index)}>
      {selection && <td>{selection(row)}</td>}
      <td><div className="entry-location">{name(row)}<div className="file-item-meta">
        <small className="location-path" title={location(row)}>{location(row)}</small>{fileCount(row)}
      </div></div></td>
      <td className="source-column" title={row.sourceName}>{row.sourceName || '—'}</td><td className="size-column">{amount(row, 'size')}</td>
      {showAllocated && <td className="allocated-column">{row.cloud ? '—' : amount(row, 'allocated')}</td>}
      <td className="modified-column">{date(row.modified, { dateStyle: 'medium' })}</td>
      {cleanup && <td className="cleanup-column">{cleanup(row)}</td>}
    </tr>)}</tbody>
  </table></Card>;
}
