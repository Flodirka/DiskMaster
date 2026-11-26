import React, { useEffect, useState } from 'react';
import { ArrowRight } from 'lucide-react';
import { useLocale } from './locale.jsx';

const { Badge, Button, Card } = window.AGDV;

export default function AgentPanel({ folders, plan, busy, send, size }) {
  const { tr, date } = useLocale();
  const [excluded, setExcluded] = useState([]);

  const proposed = plan.proposedMoves ?? [];
  const moves = new Map(proposed.map(item => [item.fileId, { ...item, source: item.path, type: 'move' }]));
  for (const item of plan.items) moves.set(item.fileId, { ...item, type: 'move' });
  const rows = [...moves.values()].map(item => ({ ...item, stepKey: 'move:' + item.fileId })).concat((plan.evidence?.actions ?? []).map((item, index) => ({
    ...item, index, stepKey: 'action:' + index,
    fileId: item.file?.id, source: item.file?.path || item.folder?.path, allocated: item.file?.allocated ?? item.indexedAllocated,
    destination: item.keeper?.path, cloud: item.file?.cloud || item.folder?.cloud
  })));
  useEffect(() => { setExcluded(plan.includedSteps ? rows.map(item => item.stepKey).filter(key => !plan.includedSteps.includes(key)) : []); },
    [plan.id, plan.includedSteps]);
  const included = rows.filter(item => !excluded.includes(item.stepKey));
  const cleanup = included.filter(item => item.type === 'recycle' && item.state === 'Ready');
  const complete = plan.started && included.length > 0 && included.every(item => ['Completed', 'Recycled', 'Moved', 'AlreadyMoved'].includes(item.state));
  const ready = plan.items.filter(item => item.state === 'Ready');
  const selected = ready.filter(item => !excluded.includes('move:' + item.fileId));
  const active = plan.active && (plan.request?.scanRequestId || plan.kind === 'health-plan' || !folders || plan.revision === folders.revision);
  const canChooseDestination = proposed.some(item => item.state === 'Ready' || item.state === 'Blocked')
    && plan.items.every(item => !['Moving', 'Moved', 'Copied', 'AlreadyMoved'].includes(item.state));
  const labels = {
    move: tr('Move', 'Перенос'), recycle: tr('Recycle file', 'Файл в корзину'), recycle_duplicate: tr('Recycle duplicate', 'Дубликат в корзину'), review: tr('Manual step', 'Ручной шаг')
  };
  const states = {
    Ready: [tr('Ready', 'Готов'), 'success'], Blocked: [tr('Blocked', 'Заблокирован'), 'active'],
    Moving: [tr('Moving', 'Переносится'), 'active'], Moved: [tr('Moved', 'Перенесён'), 'success'],
    Skipped: [tr('Skipped', 'Пропущен'), 'muted'], Copied: [tr('Copied', 'Скопирован'), 'muted'],
    AlreadyAbsent: [tr('Already absent', 'Уже отсутствует'), 'muted'],
    AlreadyMoved: [tr('Already moved', 'Уже перенесён'), 'success'],
    Recycled: [tr('Recycled', 'В корзине'), 'success'],
    Completed: [tr('Completed', 'Завершён'), 'success'],
    Changed: [tr('Changed', 'Изменён'), 'active'], Unavailable: [tr('Unavailable', 'Недоступен'), 'active']
  };

  return <Card className="panel-stack">
    <div className="section-heading">
      <h3>{plan.kind === 'health-plan' || plan.mode === 'space'
        ? tr('Cleanup plan', 'План очистки') : tr('Reorganization plan', 'План реорганизации')} #{plan.id}</h3>
      <Badge tone={plan.started ? 'active' : 'muted'}>
        {complete ? tr('Complete', 'Завершён') : plan.started ? tr('In progress', 'В работе') : rows.length ? tr('Draft', 'Черновик') : tr('Assessment', 'Анализ')}
      </Badge>
      {!plan.started && rows.length > 0 && <Button disabled={busy || !active || !included.some(item => item.state === 'Ready')}
        onClick={() => send('agentActivate', { id: plan.id, steps: included.map(item => item.stepKey) })}>
        {tr('Activate selected steps', 'Активировать выбранные шаги')} ({included.length})</Button>}
      {canChooseDestination && <Button disabled={busy || !active} onClick={() => send('agentPreviewMoves', { id: plan.id })}>
        {plan.items.length ? tr('Change destination', 'Изменить назначение') : tr('Choose destination', 'Выбрать назначение')}
      </Button>}
      {ready.length > 0 && <Button disabled={busy || !active || !plan.started || !selected.length} onClick={() => send('agentApply', {
        id: plan.id, files: selected.map(item => item.fileId)
      })}>{tr('Move selected', 'Переместить выбранные')} ({selected.length})</Button>}
      {cleanup.length > 0 && <Button disabled={busy || !active || !plan.started}
        onClick={() => send('agentCleanup', { id: plan.id, steps: cleanup.map(item => item.index) })}>
        {tr('Review and recycle selected', 'Проверить и отправить выбранные в корзину')} ({cleanup.length})</Button>}
    </div>
    {plan.checkedAt && <p role="status">{tr('Checked', 'Проверен')} {date(plan.checkedAt, { dateStyle: 'short', timeStyle: 'medium' })}
      {plan.check && ` · ${tr('Ready', 'Готово')}: ${plan.check.ready} · ${tr('Changed', 'Изменено')}: ${plan.check.changed} · ${tr('Unavailable', 'Недоступно')}: ${plan.check.unavailable} · ${tr('Absent', 'Отсутствует')}: ${plan.check.absent}`}</p>}
    {plan.evidence?.findings?.length > 0 && <ul>{plan.evidence.findings.map((finding, index) => <li key={index}>{finding}</li>)}</ul>}
    {plan.evidence?.schemaVersion >= 3 && <details><summary>{tr('Source coverage', 'Охват источников')}</summary>
      <ul>{plan.evidence.coverage.map(item => <li key={item.source}><strong>{item.source}</strong> · {item.files} {tr('indexed files', 'файлов в индексе')}: {item.finding}</li>)}</ul>
    </details>}
    {!rows.length ? <p className="muted">{tr('No file operations are proposed by this assessment.', 'По результатам анализа операции с файлами не предложены.')}</p> : <>
      {!active && <p>{tr('Access scope changed. Request a new plan.', 'Область доступа изменилась. Запросите новый план.')}</p>}
      <div className="plan-table-scroll"><table className="ho-object-table plan-action-table">
        <thead><tr>
          <th scope="col">{tr('Include', 'Включить')}</th><th scope="col">{tr('Action', 'Действие')}</th>
          <th scope="col">{tr('Source and destination', 'Источник и назначение')}</th>
          <th scope="col">{tr('On disk', 'На диске')}</th><th scope="col">{tr('Status', 'Статус')}</th>
        </tr></thead>
        <tbody>{rows.map(item => {
          const key = item.stepKey;
          const checked = !excluded.includes(key);
          const canSelect = !['Completed', 'Recycled', 'Moved', 'AlreadyMoved', 'Moving'].includes(item.state);
          return <tr key={key}>
            <td>{canSelect && <input type="checkbox" checked={checked} disabled={busy || !active}
              aria-label={tr('Include ', 'Включить ') + item.source}
              onChange={() => {
                const next = checked ? [...excluded, key] : excluded.filter(id => id !== key);
                setExcluded(next);
                send('agentSelect', { id: plan.id, steps: rows.filter(row => !next.includes(row.stepKey)).map(row => row.stepKey) });
              }} />}</td>
            <td>{labels[item.type]}</td>
            <td className="plan-file">
              <strong>{item.source}</strong>
              {(item.destination || item.relativePath) && <p className="destination-path">
                <ArrowRight size={14} aria-hidden="true" />{item.destination || item.relativePath}
              </p>}
              {item.reason && <p className="muted">{item.reason}</p>}
              {item.indexedFiles != null && <p className="muted">{tr('Indexed scope: ', 'Область индекса: ')}{item.indexedFiles} {tr('files', 'файлов')} · {size(item.indexedBytes)}</p>}
              {item.procedure && <p>{item.procedure}</p>}
              {item.completion && <p><strong>{tr('Complete when: ', 'Условие завершения: ')}</strong>{item.completion}</p>}
              {item.result && <p>{item.result}</p>}
            </td>
            <td>{item.allocated == null ? '—' : size(item.allocated)}</td>
            <td>
              <Badge tone={states[item.state]?.[1]}>{item.type === 'move' && !item.destination && item.state === 'Ready'
                ? tr('Needs destination', 'Нужно назначение') : states[item.state]?.[0] ?? item.state}</Badge>
              <div className="actions">
                {!item.cloud && <Button variant="ghost" size="sm" disabled={busy}
                  onClick={() => send('agentLocate', { id: plan.id, path: item.source })}>{tr('Open folder', 'Открыть папку')}</Button>}
                {item.type === 'review' && item.state === 'Ready' && <Button variant="outline" size="sm" disabled={busy || !active || !checked || !plan.started}
                  onClick={() => send('agentComplete', { id: plan.id, step: item.index })}>{tr('Mark complete', 'Отметить выполнение')}</Button>}
                {item.type === 'recycle_duplicate' && item.state === 'Ready' && <Button variant="outline" size="sm" disabled={busy || !active || !checked || !plan.started}
                  onClick={() => send('agentRecycle', { id: plan.id, file: item.fileId })}>{tr('Review and recycle', 'Проверить и переместить в корзину')}</Button>}
              </div>
            </td>
          </tr>;
        })}</tbody>
      </table></div>
    </>}
  </Card>;
}
