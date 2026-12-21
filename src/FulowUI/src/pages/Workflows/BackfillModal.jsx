import { useMemo, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import Icon from '../../components/Icon'
import InfoTip from '../../components/InfoTip'
import DateTimePicker from '../../components/DateTimePicker'
import CronExpressionInput from '../../components/CronExpressionInput'
import TimeZonePicker from '../../components/TimeZonePicker'
import ModalPortal from '../../components/ModalPortal'
import { NumberInput, Switch } from '../../components/JobDataForm/fields'
import workflowService from '../../services/workflowService'
import { formatDate } from '../../utils/dateUtils'
import { formatNumber } from '../../i18n/format'
import { getApiErrorMessage } from '../../utils/errorUtils'
import { reportToTour } from '../../utils/tour'
import { localDateTimeInputToIso, toLocalDateTimeInput } from '../../utils/dateUtils'
import { MAX_PARALLEL, validateBackfill } from './backfills'
import '../../components/TriggerWorkflowModal.css'
import '../../components/JobDataForm/JobDataForm.css'
import './Backfills.css'

/** Midnight of a day some days ago, as a wall clock value for the pickers. */
function daysAgo(days) {
  const d = new Date()
  d.setHours(0, 0, 0, 0)
  d.setDate(d.getDate() - days)

  return toLocalDateTimeInput(d)
}

/**
 * Starts a backfill: the workflow once for every slot of its schedule in a period. Each run reads its slot as
 * run.logicalDate.
 */
function BackfillModal({ workflow, onClose, onStarted }) {
  const { t } = useTranslation('workflows')
  const [from, setFrom] = useState(() => daysAgo(7))
  const [to, setTo] = useState(() => daysAgo(0))
  const [cronExpression, setCronExpression] = useState(workflow.cronExpression || '')
  const [timeZoneId, setTimeZoneId] = useState(workflow.timeZoneId || 'UTC')
  const [maxParallel, setMaxParallel] = useState(1)
  const [newestFirst, setNewestFirst] = useState(false)
  const [stopOnFailure, setStopOnFailure] = useState(false)
  const [preview, setPreview] = useState(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState(null)

  const request = useMemo(() => ({
    workflowId: workflow.id,
    from: localDateTimeInputToIso(from),
    to: localDateTimeInputToIso(to),
    cronExpression: cronExpression?.trim() && cronExpression.trim() !== workflow.cronExpression ? cronExpression.trim() : null,
    timeZoneId: timeZoneId && timeZoneId !== workflow.timeZoneId ? timeZoneId : null,
    maxParallel,
    newestFirst,
    stopOnFailure,
  }), [workflow, from, to, cronExpression, timeZoneId, maxParallel, newestFirst, stopOnFailure])

  const problem = validateBackfill({ ...request, cronExpression, hasSchedule: !!workflow.cronExpression })

  // Any change makes the preview out of date.
  const change = (setter) => (value) => { setter(value); setPreview(null); setError(null) }

  const send = async (dryRun) => {
    if (problem) {
      setError(t(`backfill.errors.${problem}`, { max: MAX_PARALLEL }))
      return
    }

    setBusy(true)
    setError(null)

    try {
      const response = await workflowService.createBackfill({ ...request, dryRun })

      if (!response?.isSuccess) {
        setError(response?.messages?.[0]?.message || t('backfill.failed'))
        return
      }

      if (dryRun) {
        setPreview(response.data)
        return
      }

      reportToTour('workflow backfill started')
      onStarted(response.data)
    } catch (err) {
      setError(getApiErrorMessage(err, t('backfill.failed')))
    } finally {
      setBusy(false)
    }
  }

  return (
    <ModalPortal>
      <div className="modal-overlay" onClick={() => !busy && onClose()}>
        <div className="modal-content wbf-modal" role="dialog" aria-modal="true" aria-label={t('backfill.title')} onClick={e => e.stopPropagation()}>
          <div className="modal-header">
            <h2><Icon name="history" size={22} /> {t('backfill.title')}</h2>
            <button className="modal-close-btn" onClick={onClose} disabled={busy} aria-label={t('common:actions.close')}>
              <Icon name="close" size={20} />
            </button>
          </div>

          <div className="modal-body twm-body">
            <p className="wbf-intro">{t('backfill.intro')}</p>

            <div className="wbf-grid">
              <div className="twm-field">
                <label className="twm-label" htmlFor="wbf-from"><InfoTip text={t('backfill.hints.from')} />{t('backfill.from')}</label>
                <DateTimePicker id="wbf-from" value={from} onChange={e => change(setFrom)(e.target.value)} clearable={false} disabled={busy} />
              </div>
              <div className="twm-field">
                <label className="twm-label" htmlFor="wbf-to"><InfoTip text={t('backfill.hints.to')} />{t('backfill.to')}</label>
                <DateTimePicker id="wbf-to" value={to} onChange={e => change(setTo)(e.target.value)} clearable={false} disabled={busy} />
              </div>
            </div>
            <span className="twm-hint twm-hint--below">{t('backfill.localTime', { zone: Intl.DateTimeFormat().resolvedOptions().timeZone })}</span>

            <div className="wbf-grid">
              <div className="twm-field">
                <label className="twm-label"><InfoTip text={workflow.cronExpression ? t('backfill.hints.schedule') : t('backfill.hints.scheduleRequired')} />{t('backfill.schedule')}</label>
                <CronExpressionInput value={cronExpression} onChange={e => change(setCronExpression)(e?.target ? e.target.value : e)} disabled={busy} required={!workflow.cronExpression} />
              </div>
              <div className="twm-field">
                <label className="twm-label" htmlFor="wbf-zone"><InfoTip text={t('backfill.hints.timeZone')} />{t('backfill.timeZone')}</label>
                <TimeZonePicker id="wbf-zone" value={timeZoneId} onChange={e => change(setTimeZoneId)(e?.target ? e.target.value : e)} disabled={busy} />
              </div>
            </div>

            <div className="twm-field">
              <label className="twm-label" htmlFor="wbf-parallel"><InfoTip text={t('backfill.hints.maxParallel', { max: MAX_PARALLEL })} />{t('backfill.maxParallel')}</label>
              <NumberInput id="wbf-parallel" value={maxParallel} onChange={change(setMaxParallel)} min={1} max={MAX_PARALLEL} integer disabled={busy} />
            </div>

            <div className="wbf-switches">
              <Switch id="wbf-newest" checked={newestFirst} onChange={change(setNewestFirst)} label={t('backfill.newestFirst')} disabled={busy} />
              <Switch id="wbf-stop" checked={stopOnFailure} onChange={change(setStopOnFailure)} label={t('backfill.stopOnFailure')} disabled={busy} />
            </div>

            {preview && (
              <div className="wbf-preview" role="status" data-tour-state="backfill-previewed">
                <strong>{t('backfill.previewCount', { count: preview.totalSlots, formatted: formatNumber(preview.totalSlots) })}</strong>
                <ul>
                  {(preview.previewSlots || []).map(slot => <li key={slot} className="wv-mono">{formatDate(slot)}</li>)}
                </ul>
                {preview.totalSlots > (preview.previewSlots?.length || 0) && <span className="wv-dim">{t('backfill.previewMore', { count: preview.totalSlots - preview.previewSlots.length })}</span>}
              </div>
            )}

            {error && <span className="twm-error" role="alert">{error}</span>}
          </div>

          <div className="modal-footer">
            <button className="dtl-btn dtl-btn--secondary" onClick={onClose} disabled={busy}>{t('common:actions.cancel')}</button>
            <button className="dtl-btn dtl-btn--secondary" data-tour="backfill.preview" onClick={() => send(true)} disabled={busy}>
              <Icon name="event_list" size={16} /> {t('backfill.preview')}
            </button>
            <button className="dtl-btn dtl-btn--primary" data-tour="backfill.start" onClick={() => send(false)} disabled={busy}>
              <Icon name={busy ? 'hourglass_empty' : 'play_arrow'} size={16} /> {t('backfill.start')}
            </button>
          </div>
        </div>
      </div>
    </ModalPortal>
  )
}

BackfillModal.propTypes = {
  workflow: PropTypes.shape({
    id: PropTypes.string.isRequired,
    cronExpression: PropTypes.string,
    timeZoneId: PropTypes.string,
  }).isRequired,
  onClose: PropTypes.func.isRequired,
  onStarted: PropTypes.func.isRequired,
}

export default BackfillModal
