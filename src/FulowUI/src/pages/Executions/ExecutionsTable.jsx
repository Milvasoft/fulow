import { useState, useEffect } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import {
  SelectionBar,
  BulkDeleteButton,
  TimeCell,
  StatusCell,
  DurationCell,
  OpenCell,
  TableEmpty,
  TableFooter,
} from '../../components/TableParts'
import { formatDateTime, formatDurationMs } from '../../utils/dateUtils'
import { occurrenceStatusOf, SCHEDULED_STEP, occurrenceDurationMs } from '../../utils/occurrenceStatus'
import { formatDateTimeIntl, formatTimeIntl } from '../../i18n/format'
import { useTranslation } from 'react-i18next'
import { useWorkerCoverage } from '../../hooks/useWorkerCoverage'
import { unservedReason } from '../../utils/workerCoverage'
import { UnservedWorkerBadge } from '../../components/UnservedWorkerBadge'

 

/**
 * The executions list.
 *
 * The columns are:
 *
 *   selection · how it went · the job (title + type) · worker · created · started and
 *   completed · how long · open
 *
 * Status comes first because it is what the page is scanned for. Started and completed are one
 * column of clock times: as three relative times ("19 minutes ago", three times) the row said
 * the same thing three times, and the gap between queueing and starting could not be read.
 *
 * Separate from `OccurrenceTable`, which the job detail page renders inside a card that
 * already has its own header and filters.
 */

function ExecutionsTable({
  occurrences = [],
  flashIds,
  loading,
  totalCount,
  pageSize,
  onPageSizeChange,
  hasNextPage,
  hasPreviousPage,
  onNextPage,
  onPreviousPage,
  onBulkDelete,
}) {
  const { t } = useTranslation('executions')
  // Worker ids no worker of this project serves: queued executions on them are never picked up.
  const unserved = useWorkerCoverage()
  const navigate = useNavigate()
  const [selected, setSelected] = useState([])

  // Running rows show a duration counting up, so the clock has to move. Only while
  // something is actually running - otherwise this would re-render the whole table once a
  // second for nothing.
  const [now, setNow] = useState(Date.now())
  const hasRunning = occurrences.some(o => o.status === 1)

  useEffect(() => {
    if (!hasRunning) return

    const timer = setInterval(() => setNow(Date.now()), 1000)

    return () => clearInterval(timer)
  }, [hasRunning])

  // Queued and running rows cannot be deleted, so they are not selectable either.
  const selectable = occurrences.filter(o => o.status !== 0 && o.status !== 1)
  const allSelected = selectable.length > 0 && selected.length === selectable.length

  const toggleAll = () => setSelected(allSelected ? [] : selectable.map(o => o.id))

  const toggleOne = (id) =>
    setSelected(current => current.includes(id) ? current.filter(x => x !== id) : [...current, id])

  // Scale for the duration bars, recomputed per page so they compare what is on screen
  // rather than against an absolute the user cannot see.
  const maxMs = Math.max(0, ...occurrences.map(o => occurrenceDurationMs(o, now) ?? 0))

  return (
    <div className="mv-table-card">
      <SelectionBar count={selected.length} onClear={() => setSelected([])}>
        <BulkDeleteButton onClick={() => { onBulkDelete?.(selected); setSelected([]) }} />
      </SelectionBar>

      <div className="mv-table-scroll">
        <table className="mv-table is-stacked">
          <thead>
            <tr>
              <th className="mv-col-check">
                <input
                  type="checkbox"
                  checked={allSelected}
                  onChange={toggleAll}
                  disabled={selectable.length === 0}
                  aria-label={t('common:actions.selectAll')}
                />
              </th>
              <th className="mv-col-tight">{t('common:fields.status')}</th>
              <th>{t('fields.job')}</th>
              <th className="mv-col-completed">{t('fields.worker')}</th>
              <th className="mv-col-tight">{t('common:fields.created')}</th>
              <th className="mv-col-tight mv-col-created">{t('common:fields.startedAt')} – {t('common:fields.completedAt')}</th>
              <th className="mv-col-tight mv-col-duration">{t('common:fields.duration')}</th>
              <th className="mv-col-open" aria-label={t('common:actions.open')} />
            </tr>
          </thead>

          <tbody>
            {occurrences.length === 0 && !loading && (
              <TableEmpty colSpan={8} message={t('table.empty')} />
            )}

            {occurrences.map(occurrence => {
              const status = occurrenceStatusOf(occurrence)
              const ms = occurrenceDurationMs(occurrence, now)
              const name = occurrence.jobDisplayName || occurrence.jobName || t('table.unknownJob')
              const jobTech = occurrence.jobName && occurrence.jobName !== name ? occurrence.jobName : null

              return (
                <tr
                  key={occurrence.id}
                  className={`mv-table-row is-clickable tone-${status.tone}${flashIds?.has(occurrence.id) ? ' is-new' : ''}`}
                  onClick={() => navigate(`/occurrences/${occurrence.id}`)}
                >
                  <td className="mv-col-check" onClick={(e) => e.stopPropagation()}>
                    <input
                      type="checkbox"
                      checked={selected.includes(occurrence.id)}
                      onChange={() => toggleOne(occurrence.id)}
                      disabled={occurrence.status === 0 || occurrence.status === 1}
                      aria-label={t('table.selectExecution')}
                    />
                  </td>

                  <td className="mv-col-tight">
                    <StatusCell status={status} spinning={occurrence.status === 1} title={status === SCHEDULED_STEP ? t('shared:occurrenceStatus.startsAt', { time: formatDateTimeIntl(occurrence.scheduledAt) }) : undefined} />
                    {(occurrence.status === 0 || (occurrence.status === 3 && !occurrence.startTime)) && <UnservedWorkerBadge item={unservedReason(unserved, occurrence.workerId)} />}
                  </td>

                  <td className="is-lead">
                    {/* The name links to the job; the row opens the execution. Two
                        destinations, so the inner one stops the row handler. */}
                    {occurrence.jobId ? (
                      <Link
                        to={`/jobs/${occurrence.jobId}`}
                        className="mv-table-primary"
                        onClick={(e) => e.stopPropagation()}
                      >
                        {name}
                      </Link>
                    ) : (
                      <span className="mv-table-primary">{name}</span>
                    )}
                    {jobTech && <span className="mv-table-muted">{jobTech}</span>}
                  </td>

                  <td className="mv-col-completed">{occurrence.workerId || t('table.noWorker')}</td>

                  <td className="mv-col-tight">
                    <TimeCell value={occurrence.createdAt} />
                  </td>

                  <td className="mv-col-tight mv-col-created">
                    {occurrence.startTime ? (
                      <span title={[occurrence.startTime, occurrence.endTime].filter(Boolean).map(formatDateTime).join(' – ')}>
                        {formatTimeIntl(occurrence.startTime)}
                        {' – '}
                        {occurrence.endTime ? formatTimeIntl(occurrence.endTime) : occurrence.status === 1 ? t('table.running') : '—'}
                      </span>
                    ) : t('table.notStarted')}
                  </td>

                  <td className="mv-col-tight mv-col-duration">
                    <DurationCell ms={ms} text={formatDurationMs(ms)} maxMs={maxMs} />
                  </td>

                  <OpenCell />
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>

      <TableFooter
        totalCount={totalCount}
        noun={t('table.noun')}
        pageSize={pageSize}
        onPageSizeChange={onPageSizeChange}
        hasNext={hasNextPage}
        hasPrevious={hasPreviousPage}
        onNext={onNextPage}
        onPrevious={onPreviousPage}
      />
    </div>
  )
}

export default ExecutionsTable
