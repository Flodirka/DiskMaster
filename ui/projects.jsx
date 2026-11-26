import React, { useEffect, useState } from 'react';
import { ArrowUpRight, Pencil, Sparkles, Trash2, X } from 'lucide-react';
import { CleanupMark } from './cleanup.jsx';
import { FileItems } from './files.jsx';
import { useLocale } from './locale.jsx';

const { Button, Card, IconButton } = window.AGDV;
const nameOf = path => path.split(/[\\/]/).filter(Boolean).at(-1) ?? path;

export default function Projects({ data, projectId, busy, send, openEntry, openAgent, onClose, marks, format, size, order, setOrder,
  sourceFilter, roots }) {
  const { tr } = useLocale();
  const current = data?.items.find(item => item.id === projectId);
  const creating = projectId === 'new';
  const [rename, setRename] = useState(false);
  const [name, setName] = useState('');
  useEffect(() => { setRename(false); setName(''); }, [projectId, current?.name]);
  const entries = current?.entries.filter(entry => (!sourceFilter || entry.source === sourceFilter) &&
    !current.entries.some(folder => {
      if (folder === entry || !folder.directory || folder.source !== entry.source) return false;
      const separator = entry.source.startsWith('rclone:') ? '/' : '\\';
      const path = folder.path.endsWith(separator) || folder.path.endsWith(':') ? folder.path : folder.path + separator;
      return entry.path !== path && (separator === '/' ? entry.path.startsWith(path) : entry.path.toUpperCase().startsWith(path.toUpperCase()));
    })) ?? [];

  return <div className="panel-stack project-content">
      {current && <div className="actions project-options">
        <Button variant="outline" size="sm" disabled={busy || !current.entries.length} onClick={() => openAgent(current)}>
          <Sparkles size={15} aria-hidden="true" />{tr('Request reorganization', 'Запросить реорганизацию')}
        </Button>
        <IconButton label={tr('Rename project', 'Переименовать проект')} variant="ghost" disabled={busy}
          onClick={() => { setName(current.name); setRename(true); }}><Pencil size={16} aria-hidden="true" /></IconButton>
        <IconButton label={tr('Delete project', 'Удалить проект')} variant="ghost" disabled={busy} onClick={() => send('projectDelete', { id: current.id })}><Trash2 size={16} aria-hidden="true" /></IconButton>
      </div>}
    {(creating || rename) && <Card>
      <form className="workspace-form" onSubmit={event => {
        event.preventDefault();
        if (!busy && name.trim()) send(creating ? 'projectCreate' : 'projectRename', { id: current?.id, name });
      }}>
        <label>{tr('Project name', 'Имя проекта')}<input autoFocus className="agdv-input" value={name} maxLength={80} required onChange={event => setName(event.target.value)} /></label>
        <Button type="submit" disabled={busy || !name.trim()}>{creating ? tr('Create', 'Создать') : tr('Save', 'Сохранить')}</Button>
        <Button variant="ghost" onClick={() => creating ? onClose() : setRename(false)}>{tr('Cancel', 'Отмена')}</Button>
      </form>
    </Card>}
    {current && <section className="data-panel" aria-label={tr('Project contents', 'Файлы и папки проекта')}>
      {entries.length ? <>
        <FileItems items={entries.map(entry => ({ ...entry, name: nameOf(entry.path), sourceName: roots.get(entry.source)?.root ?? entry.source,
          kind: entry.directory ? 'Папка' : 'Файл' }))}
          format={format} size={size} open={entry => openEntry(entry, true)} order={order} setOrder={setOrder}
          cleanup={entry => <span className="actions">
            <CleanupMark entry={entry} marks={marks} busy={busy} send={send} />
            <IconButton label={tr('Show original location: ', 'Показать исходное расположение: ') + entry.path} variant="ghost"
              disabled={busy} onClick={() => openEntry(entry)}><ArrowUpRight size={16} aria-hidden="true" /></IconButton>
            <IconButton label={tr('Remove from project: ', 'Убрать из проекта: ') + entry.path} variant="ghost" disabled={busy}
              onClick={() => send('projectRemoveEntry', { id: current.id,
                entry: { source: entry.source, path: entry.path, directory: entry.directory } })}><X size={16} aria-hidden="true" /></IconButton>
          </span>} />
      </> : <div className="panel-empty project-empty">
        <p>{sourceFilter ? tr('This project has no links from the selected source.', 'В проекте нет ссылок из выбранного источника.') :
          tr('Browse a source and add files or folders to this project.', 'Откройте источник и добавьте файлы или папки в этот проект.')}</p>
        <Button variant="outline" size="sm" onClick={onClose}>{tr('Browse sources', 'Открыть источники')}</Button>
      </div>}
    </section>}
  </div>;
}
