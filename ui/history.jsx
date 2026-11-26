import React, { useEffect, useRef, useState } from 'react';
import { ArrowLeft, CircleCheck, CopyCheck, History, ListChecks, ScanLine, TriangleAlert, X } from 'lucide-react';
import { DuplicateGroups } from './health-overview.jsx';
import ScanReport from './scan-report.jsx';
import { useLocale } from './locale.jsx';

const { Button, IconButton } = window.AGDV;
const reportActions = { open: 'historyFolder', up: 'historyUp', issues: 'historyIssues', duplicatePage: 'historyDuplicatePage' };

export default function HistoryControl({ host, send, view, size }) {
  const { tr, date } = useLocale();
  const dialog = useRef(null);
  const sequence = useRef(0);
  const [tab, setTab] = useState('scans');
  const [list, setList] = useState(null);
  const [entry, setEntry] = useState(null);
  const [details, setDetails] = useState(null);
  const [error, setError] = useState('');
  const [section, setSection] = useState('folders');
  const [loading, setLoading] = useState(false);
  const tabs = [['scans', tr('Scans', 'Сканирования')], ['plans', tr('Plans', 'Планы')]];

  useEffect(() => {
    const receive = ({ data }) => {
      if (data.request !== sequence.current) return;
      if (data.type === 'historyList') setList(data);
      else if (data.type === 'historyDetails') setDetails(old => ({ ...old, ...data }));
      else if (data.type === 'historyError') setError(data.text);
      else return;
      setLoading(false);
    };
    host?.addEventListener('message', receive);
    return () => host?.removeEventListener('message', receive);
  }, [host]);

  const request = (type, args) => {
    setError('');
    setLoading(true);
    send(type, { ...args, request: ++sequence.current });
  };
  const showList = (kind, offset = 0) => {
    setTab(kind);
    setEntry(null);
    setDetails(null);
    setList(null);
    request('history', { kind, offset });
  };
  const open = () => {
    showList(view === 'placement' ? 'plans' : 'scans');
    dialog.current.showModal();
  };
  const close = () => send('historyClose', { request: ++sequence.current });
  const openEntry = item => {
    setEntry(item);
    setDetails(null);
    setSection('folders');
    request('openHistory', { id: item.id });
  };
  const reportSend = (type, args) => request(reportActions[type], args);
  const operation = key => ({
    Move: tr('File move', 'Перенос файлов'), Recycle: tr('Recycle duplicate', 'Дубликат в корзину'),
    Verify: tr('Verify manual moves', 'Проверка ручного переноса')
  })[key] || key;
  const state = key => ({
    Complete: tr('Complete', 'Завершено'), 'Завершён': tr('Complete', 'Завершено'),
    Partial: tr('Partial', 'Частично'), 'Частичный': tr('Partial', 'Частично'),
    Running: tr('Running', 'Выполняется'), Interrupted: tr('Interrupted', 'Прервано'),
    Pending: tr('Pending', 'Ожидает'), Failed: tr('Failed', 'Ошибка'), Skipped: tr('Skipped', 'Пропущено'),
    Moved: tr('Moved', 'Перенесено'), Copied: tr('Copied', 'Скопировано'),
    Recycled: tr('Recycled', 'В корзине'), Unavailable: tr('Unverified', 'Не подтверждено'),
    Verified: tr('Verified', 'Проверено'), Unverified: tr('Unverified', 'Не подтверждено')
  })[key] || key;
  const heading = item => item.kind === 'scan' ? tr('Scan', 'Сканирование')
    : item.kind === 'duplicates' ? tr('Duplicate scan', 'Поиск дубликатов') : operation(item.title);
  const timestamp = item => date(item.created, { dateStyle: 'medium', timeStyle: 'short' });

  return <>
    <IconButton label={tr('History', 'История')} variant="ghost" aria-haspopup="dialog" onClick={open}>
      <History size={16} aria-hidden="true" />
    </IconButton>
    <dialog className={'tool-dialog a3-dialog history-dialog' + (entry ? ' history-detail' : '')} ref={dialog}
      onClose={close} aria-labelledby="history-title">
      <div className="dialog-heading"><h2 id="history-title">{tr('History', 'История')}</h2>
        <IconButton label={tr('Close', 'Закрыть')} variant="ghost" onClick={() => dialog.current.close()}>
          <X size={16} aria-hidden="true" />
        </IconButton>
      </div>
      <div className="actions" role="tablist" aria-label={tr('History', 'История')} onKeyDown={event => {
        if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
        event.preventDefault();
        const index = event.key === 'Home' ? 0 : event.key === 'End' ? 1 : tab === 'scans' ? 1 : 0;
        event.currentTarget.querySelectorAll('[role=tab]')[index]?.focus();
        showList(tabs[index][0]);
      }}>
        {tabs.map(([id, label]) => <Button key={id} id={'history-tab-' + id} role="tab" aria-selected={tab === id}
          aria-controls="history-content" tabIndex={tab === id ? 0 : -1} variant={tab === id ? 'secondary' : 'ghost'}
          onClick={() => { if (tab !== id || entry) showList(id); }}>{label}</Button>)}
      </div>
      <div id="history-content" className="history-content" role="tabpanel" aria-labelledby={'history-tab-' + tab} aria-busy={loading}>
        {entry && <div className="section-heading">
          <Button variant="ghost" size="sm" onClick={() => showList(tab, list.offset)}>
            <ArrowLeft size={15} aria-hidden="true" />{tr('Back', 'Назад')}
          </Button>
          <span className="muted">{heading(entry)} · {timestamp(entry)}</span>
        </div>}
        {loading && <p role="status" className="muted">{entry ? tr('Opening…', 'Открытие…') : tr('Reading history…', 'Чтение истории…')}</p>}
        {error && <p role="alert">{error}</p>}
        {!entry && list?.entries.length > 0 && <div className="provider-list">
          {list.entries.map(item => {
            const Icon = item.kind === 'scan' ? ScanLine : item.kind === 'duplicates' ? CopyCheck : ListChecks;
            const complete = item.status === 'Complete' || item.status === 'Завершён';
            const partial = item.status === 'Partial' || item.status === 'Частичный';
            return <button type="button" className="provider-row scan-history-row" title={item.kind === 'scan' ? item.title : undefined}
              key={item.id} onClick={() => openEntry(item)}>
              <Icon size={16} aria-hidden="true" />
              <span className="provider-text"><strong>{heading(item)}</strong>
                <small>{timestamp(item)}{item.kind === 'scan' ? ' · ' + item.title : ''}</small>
              </span>
              <span className={'provider-state' + (complete ? ' online' : '')}>
                {complete ? <CircleCheck size={16} aria-hidden="true" /> : partial ? <TriangleAlert size={16} aria-hidden="true" /> : null}
                {state(item.status)}
              </span>
            </button>;
          })}
        </div>}
        {!entry && list?.entries.length === 0 && <p className="muted">{tab === 'scans'
          ? tr('No scans yet.', 'Сканирований пока нет.') : tr('No plan applications yet.', 'План пока не применялся.')}</p>}
        {!entry && (list?.offset > 0 || list?.more) && <div className="pagination">
          <Button variant="outline" disabled={!list.offset} onClick={() => showList(tab, list.offset - 30)}>{tr('Previous', 'Назад')}</Button>
          <Button variant="outline" disabled={!list.more} onClick={() => showList(tab, list.offset + 30)}>{tr('Next', 'Далее')}</Button>
        </div>}
        {details?.report && <ScanReport report={details.report} issues={details.issues} section={section}
          setSection={setSection} running={loading} volumes={[]} size={size} send={reportSend} />}
        {details?.duplicates && <DuplicateGroups duplicates={details.duplicates} busy={loading} size={size} send={reportSend} keep={{}} />}
        {details?.application && <>
          <h3>{tr('Plan', 'План')} #{details.application.planId} · {state(details.entry.status)}</h3>
          <ul className="report-history">{details.application.actions.map((item, index) => <li key={index}>
            <div><strong>{item.source}</strong>
              {item.destination && <p className="muted">{item.operation === 'Recycle' && tr('Kept copy ', 'Сохранённая копия ')}{item.destination}</p>}
              {item.result && <p>{item.result}</p>}</div>
            <span className="provider-state">{state(item.state === 'Running' && details.entry.status !== 'Running' ? 'Interrupted' : item.state)}</span>
          </li>)}</ul>
        </>}
      </div>
    </dialog>
  </>;
}
