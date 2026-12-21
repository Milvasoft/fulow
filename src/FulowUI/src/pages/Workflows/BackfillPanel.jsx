import { useCallback, useEffect, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import Icon from '../../components/Icon'
import TableActions, { ActionButton } from '../../components/TableActions'
import workflowService from '../../services/workflowService'
import { formatDate } from '../../utils/dateUtils'
import { formatNumber, formatPercent } from '../../i18n/format'
import { getApiErrorMessage } from '../../utils/errorUtils'
import { BACKFILL_ACTION, BACKFILL_STATUS, backfillActions, backfillProgress, backfillTone } from './backfills'
import './Backfills.css'

const ACTION_ICONS = { pause: 'pause', resume: 'play_arrow', cancel: 'stop', retryFailed: 'replay' }
const ACTION_INTENTS = { pause: 'edit', resume: 'primary', cancel: 'danger', retryFailed: 'primary' }

/**
 * The backfills of a workflow with their progress. Shown above the runs; empty when the workflow has none.
 */
function BackfillPanel({ workflowId, refreshKey, onChanged, confirm, showError }) {
  const { t } = useTranslation('workflows')
  const [backfills, setBackfills] = useState([])

  const load = useCallback(async () => {
    try {
      const response = await workflowService.getBackfills(workflowId)
      if (response?.isSuccess) setBackfills(response.data || [])
    } catch (err) {
      console.error('Backfills could not be loaded:', err)
    }
  }, [workflowId])

  useEffect(() => { load() }, [load, refreshKey])

  const act = async (backfill, action) => {
    const run = async () => {
      try {
        const response = await workflowService.changeBackfill(backfill.id, BACKFILL_ACTION[action])
        if (!response?.isSuccess) {
          showError(response?.messages?.[0]?.message || t('backfill.changeFailed'))
          return
        }
        await load()
        onChanged?.()
      } catch (err) {
        showError(getApiErrorMessage(err, t('backfill.changeFailed')))
      }
    }

    if ((action === 'cancel' || action === 'retryFailed') && !(await confirm(t(`backfill.confirm.${action}`, { count: backfill.failed }))))
      return

    await run()
  }

  if (backfills.length === 0) return null

  return (
    <div className="wv-card wbf-panel" data-tour="workflow.backfills">
      <div className="wv-card-h">
        <h3><Icon name="history" size={18} /> {t('backfill.listTitle')}</h3>
      </div>
      <ul className="wbf-list">
        {backfills.map(b => {
          const status = BACKFILL_STATUS[b.status] || 'running'
          const progress = backfillProgress(b)

          return (
            <li key={b.id} className="wbf-item">
              <div className="wbf-item-main">
                <span className={`wv-badge is-${backfillTone(b)}`}>{t(`backfill.status.${status}`)}</span>
                <span className="wbf-period">{formatDate(b.from)} → {formatDate(b.to)}</span>
                <span className="wv-mono wv-dim" title={b.timeZoneId}>{b.cronExpression}</span>
              </div>
              <div className="wbf-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(progress * 100)} aria-label={t('backfill.progress')}>
                <span className="wbf-bar-ok" style={{ width: `${(b.succeeded / Math.max(1, b.totalSlots)) * 100}%` }} />
                <span className="wbf-bar-bad" style={{ width: `${(b.failed / Math.max(1, b.totalSlots)) * 100}%` }} />
                <span className="wbf-bar-active" style={{ width: `${(b.active / Math.max(1, b.totalSlots)) * 100}%` }} />
              </div>
              <div className="wbf-item-foot">
                <span>
                  {t('backfill.counts', {
                    total: formatNumber(b.totalSlots),
                    succeeded: formatNumber(b.succeeded),
                    failed: formatNumber(b.failed),
                    active: formatNumber(b.active),
                    percent: formatPercent(progress, 0),
                  })}
                </span>
                {b.error && <span className="wbf-error" role="status">{b.error}</span>}
                <TableActions>
                  {backfillActions(b).map(action => (
                    <ActionButton
                      key={action}
                      intent={ACTION_INTENTS[action]}
                      icon={ACTION_ICONS[action]}
                      title={t(`backfill.actions.${action}`)}
                      onClick={() => act(b, action)}
                    />
                  ))}
                </TableActions>
              </div>
            </li>
          )
        })}
      </ul>
    </div>
  )
}

BackfillPanel.propTypes = {
  workflowId: PropTypes.string.isRequired,
  refreshKey: PropTypes.any,
  onChanged: PropTypes.func,
  confirm: PropTypes.func.isRequired,
  showError: PropTypes.func.isRequired,
}

export default BackfillPanel
