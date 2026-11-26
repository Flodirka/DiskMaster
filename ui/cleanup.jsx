import React from 'react';
import { Check, Trash2, X } from 'lucide-react';
import { useLocale } from './locale.jsx';

const { Button, Card, IconButton } = window.AGDV;
const fileName = path => path.split(/[\\/]/).filter(Boolean).at(-1) ?? path;

export function CleanupMark({ entry, marks = [], busy, send }) {
  const { tr } = useLocale();
  if (!entry?.source || !entry.path || entry.source.startsWith('rclone:')) return null;
  const marked = marks.some(item => item.source === entry.source && item.path.toUpperCase() === entry.path.toUpperCase());
  const Icon = marked ? Check : Trash2;
  return <IconButton label={(marked ? tr('Unmark ', 'Снять пометку: ') : tr('Mark for cleanup: ', 'Пометить для очистки: ')) + fileName(entry.path)}
    variant="ghost" className={marked ? 'cleanup-marked' : undefined} aria-pressed={marked} disabled={busy}
    onClick={() => send('cleanupMark', { entry, marked: !marked })}><Icon size={15} aria-hidden="true" /></IconButton>;
}

export default function CleanupList({ marks, busy, send, openEntry, openAgent }) {
  const { tr } = useLocale();
  if (!marks?.length) return null;
  return <Card className="panel-stack">
    <div className="section-heading"><h3>{tr('Marked for cleanup', 'Помечено для очистки')} ({marks.length})</h3>
      <Button variant="outline" size="sm" disabled={busy} onClick={() => openAgent(null, 'space')}>{tr('Request cleanup plan', 'Запросить план очистки')}</Button>
    </div>
    <ul className="health-list">{marks.map(entry => <li key={entry.source + entry.path}>
      <div className="health-text">
        <button className="name-link item-name" title={entry.path} onClick={() => openEntry(entry)} disabled={busy}>{fileName(entry.path)}</button>
        <small>{entry.path}</small>
      </div>
      <IconButton label={tr('Unmark ', 'Снять пометку: ') + fileName(entry.path)} variant="ghost" disabled={busy}
        onClick={() => send('cleanupMark', { entry, marked: false })}><X size={16} aria-hidden="true" /></IconButton>
    </li>)}</ul>
  </Card>;
}
