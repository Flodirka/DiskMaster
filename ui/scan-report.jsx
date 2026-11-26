import React, { useEffect, useRef, useState } from 'react';
import { ArrowDown, ArrowLeft, ArrowUp, ChevronRight, File, Folder } from 'lucide-react';
import { useLocale } from './locale.jsx';

const { Badge, Button, Card, IconButton } = window.AGDV;

function Glyph({ icon: Icon }) {
  return <Icon size={16} strokeWidth={2} aria-hidden="true" />;
}

export default function ScanReport({ report, issues, section, setSection, running, volumes, size, send }) {
  const { tr, number } = useLocale();
  const [sort, setSort] = useState({ key: 'logical', descending: true });
  const place = useRef(null);
  const moveFocus = useRef(false);
  useEffect(() => {
    if (moveFocus.current && report) {
      place.current?.focus();
      moveFocus.current = false;
    }
  }, [report]);

  const navigate = (type, args) => {
    moveFocus.current = true;
    send(type, args);
  };
  const isIssues = section === 'issues';
  const isFolders = section === 'folders';
  const scannedDisks = report && !report.canGoUp
    ? volumes.filter(disk => disk.total != null && disk.free != null && report.folders.some(folder => folder.path === disk.id))
    : [];
  const windowsUsed = scannedDisks.reduce((total, disk) => total + disk.total - disk.free, 0);
  const rows = [...(isFolders ? report?.folders ?? [] : report?.files ?? [])].sort((a, b) => {
    const x = a[sort.key], y = b[sort.key];
    if (x == null) return y == null ? 0 : 1;
    if (y == null) return -1;
    return sort.descending ? y - x : x - y;
  });
  const changeSort = key => setSort({ key, descending: sort.key !== key || !sort.descending });
  const sizeHeading = (key, title) => <th scope="col" className="numeric"
    aria-sort={sort.key === key ? (sort.descending ? 'descending' : 'ascending') : undefined}>
    <Button variant="ghost" size="sm" onClick={() => changeSort(key)}>
      {title}{sort.key === key && <Glyph icon={sort.descending ? ArrowDown : ArrowUp} />}
    </Button>
  </th>;

  return <Card tone="panel" padding="0" className="report">
    <div className="report-header">
      <div className="location">
        {report?.canGoUp && <IconButton label={tr('Go up', tr('Go up', 'На уровень выше'))} onClick={() => navigate('up')}><Glyph icon={ArrowLeft} /></IconButton>}
        <div>
          <h2 tabIndex="-1" ref={place}>{report?.path ?? tr('Scan report', 'Отчёт по сканированию')}</h2>
          {report?.status && <p className="muted scan-report-status">{report.status}</p>}
        </div>
        {report?.partial && <Badge tone="active">{tr('Partial result', 'Частичный результат')}</Badge>}
      </div>
      {report && <dl className="report-metrics">
        <div title={tr('Total file size. Compressed and sparse files can use less space on disk.', tr('Total file size. Compressed and sparse files can use less space on disk.', 'Сумма размеров файлов. Сжатые и разреженные файлы могут занимать меньше места.'))}>
          <dt>{tr('File size total', 'Размер найденных файлов')}</dt><dd>{size(report.logical)}</dd>
        </div>
        {!report.cloud && <div><dt>{tr('Measured on disk', 'Учтено на диске')}</dt><dd>{size(report.allocated)}</dd></div>}
        {scannedDisks.length > 0 && <div>
          <dt>{tr('Used according to Windows', 'Занято по данным Windows')}</dt><dd>{size(windowsUsed)}</dd>
        </div>}
      </dl>}
      <div className="report-nav" role="group" aria-label={tr('Report sections', tr('Report sections', 'Разделы отчёта'))}>
        {[['folders', tr('Folders', 'Папки')], ['files', tr('Large files', 'Крупные файлы')], ['issues', `${tr('Issues', 'Замечания')} (${number(issues.total)})`]].map(([key, title]) =>
          <Button key={key} variant={section === key ? 'secondary' : 'ghost'} aria-pressed={section === key}
            onClick={() => setSection(key)}>{title}</Button>)}
      </div>
    </div>
    {!report ? <p className="empty">{running ? tr('The report will appear when the scan ends.', 'Отчёт появится после обхода источников.') : tr('Select Scan and choose a source.', 'Нажмите «Сканировать» и выберите источники.')}</p>
    : isIssues ? <>
      {issues.total > 0 && <p className="empty">{tr('This section lists skipped paths and files whose disk usage could not be measured.', 'Здесь перечислены пути, которые пропустило сканирование, и файлы, для которых оно не смогло определить занятое место.')}</p>}
      {issues.unknownAllocation > 0 && <p className="empty">
        {tr('Known file size, unknown disk usage', 'Размер файла учтён, место на диске неизвестно')} · {number(issues.unknownAllocation)}.
        {' '}{tr('Other issues', 'Другие замечания')} · {number(issues.total - issues.unknownAllocation)}.
      </p>}
      {issues.total ? <div className="table-scroll"><table className="issues">
        <thead><tr><th scope="col">{tr('Path', 'Путь')}</th><th scope="col">{tr('Reason', 'Причина')}</th></tr></thead>
        <tbody>{issues.items.map(({ path, reason }, index) => <tr key={index}><td>{path}</td><td>{reason}</td></tr>)}</tbody>
      </table></div> : <p className="empty">{tr('This scan found no issues.', 'По этому сканированию замечаний нет.')}</p>}
      {issues.total > 100 && <div className="pagination">
        <Button variant="outline" disabled={issues.page === 0} onClick={() => send('issues', { page: issues.page - 1 })}>{tr('Previous', 'Назад')}</Button>
        <span aria-live="polite">{issues.page * 100 + 1}–{Math.min(issues.total, (issues.page + 1) * 100)} {tr('of', 'из')} {issues.total}</span>
        <Button variant="outline" disabled={(issues.page + 1) * 100 >= issues.total} onClick={() => send('issues', { page: issues.page + 1 })}>{tr('Next', 'Далее')}</Button>
      </div>}
    </> : rows.length ? <div className="table-scroll"><table>
      <thead><tr><th scope="col">{isFolders ? tr('Folder', 'Папка') : tr('File', 'Файл')}</th>{sizeHeading('logical', tr('File size', 'Размер файлов'))}{!report.cloud && sizeHeading('allocated', tr('Measured on disk', 'Учтено на диске'))}</tr></thead>
      <tbody>{rows.map((row, index) =>
        <tr key={index}>
          <td>{isFolders ? <Button variant="ghost" className="folder-link" onClick={() => navigate('open', { index: row.index })}>
            <Glyph icon={Folder} /><span>{row.path}</span><Glyph icon={ChevronRight} />
          </Button> : <span className="file-path"><Glyph icon={File} />{row.path}</span>}</td>
          <td className="numeric">{size(row.logical)}</td>
          {!report.cloud && <td className="numeric">{size(row.cloud ? null : row.allocated)}</td>}
        </tr>)}</tbody>
    </table></div> : <p className="empty">{isFolders ? tr('No subfolders found.', 'Вложенные папки не найдены.') : tr('No files found.', 'Файлы не найдены.')}</p>}
  </Card>;
}
