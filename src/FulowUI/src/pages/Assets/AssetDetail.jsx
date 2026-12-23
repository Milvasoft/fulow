import { useCallback, useEffect, useState } from 'react'
import { Link, useParams, useSearchParams } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import workflowService from '../../services/workflowService'
import Icon from '../../components/Icon'
import InfoTip from '../../components/InfoTip'
import DetailHeader, { DetailBadge } from '../../components/DetailHeader'
import { SkeletonDetail } from '../../components/Skeleton'
import { StatusCell, TableFooter, TimeCell } from '../../components/TableParts'
import { getApiErrorMessage } from '../../utils/errorUtils'
import { formatDateTimeIntl, formatNumber } from '../../i18n/format'
import useDataChanged from '../../hooks/useDataChanged'
import AssetLineageGraph from './AssetLineageGraph'
import { runStatusIcon, runStatusTone } from './assetHelpers'
import '../UserManagement/RoleList.css'
import './Assets.css'

/** One data asset: when and by which runs it was materialized, the steps that write and read it, and its lineage. */
export default function AssetDetail() {
  const { t } = useTranslation('assets')
  // The key is in the query; /assets/<key> is still read for links made before.
  const { key: pathKey } = useParams()
  const [search] = useSearchParams()
  const key = search.get('key') ?? decodeURIComponent(pathKey ?? '')
  const [asset, setAsset] = useState(null)
  const [lineage, setLineage] = useState(null)
  const [error, setError] = useState(null)

  const load = useCallback(async () => {
    try {
      setError(null)

      const [detail, graph] = await Promise.all([workflowService.getAsset(key, 100), workflowService.getAssetLineage(key, 3)])

      if (detail?.isSuccess === false) {
        setError(detail.messages?.map(m => m.message).join(' ') || t('errors.load'))
        return
      }

      setAsset(detail?.data ?? null)
      setLineage(graph?.data ?? { nodes: [], edges: [] })
    } catch (err) {
      setError(getApiErrorMessage(err, t('errors.load')))
    }
  }, [key, t])

  useEffect(() => { setAsset(null); load() }, [load])
  useDataChanged(load)

  if (error) {
    return (
      <div className="page ast-page">
        <DetailHeader backTo="/assets" backLabel={t('back')} icon="dataset" tone="bad" title={key} />
        <div className="error" role="alert">{error}</div>
      </div>
    )
  }

  if (!asset) return <SkeletonDetail />

  const last = asset.lastMaterialization
  const runStatus = (status) => status && { label: t(`runStatus.${status}`, status), tone: runStatusTone(status), icon: runStatusIcon(status) }
  const stepList = (refs) => refs?.length
    ? refs.map(r => <Link key={`${r.workflowId}:${r.stepKey}`} to={`/workflows/${r.workflowId}`} className="ast-step-ref">{r.workflowName} · {r.stepName}</Link>)
    : <span className="mv-table-dim">—</span>

  return (
    <div className="page role-list ast-page ast-detail">
      <DetailHeader
        backTo="/assets"
        backLabel={t('back')}
        icon="dataset"
        tone={asset.stale ? 'warn' : last ? 'good' : 'idle'}
        title={asset.key}
        badges={asset.stale
          ? <DetailBadge tone="warn" icon="history_toggle_off" title={t('staleBecause', { assets: (asset.staleBecause ?? []).join(', ') })}>{t('stale')}</DetailBadge>
          : last ? <DetailBadge tone="good">{t('fresh')}</DetailBadge> : <DetailBadge>{t('never')}</DetailBadge>}
        facts={[
          { key: 'refreshed', label: t('columns.refreshed'), icon: 'update', value: last ? formatDateTimeIntl(last.at) : t('never') },
          last?.logicalDate && { key: 'logical', label: t('facts.logicalDate'), icon: 'event', value: formatDateTimeIntl(last.logicalDate) },
          last && { key: 'by', label: t('columns.by'), icon: 'account_tree', value: last.workflowName ?? t('deletedWorkflow'), sub: last.stepKey },
          last?.rowCount != null && { key: 'rows', label: t('facts.rows'), icon: 'table_rows', value: formatNumber(last.rowCount) },
          { key: 'writers', label: t('facts.writers'), icon: 'edit_note', value: stepList(asset.producers), wide: true, wrap: true },
          { key: 'readers', label: t('facts.readers'), icon: 'menu_book', value: stepList(asset.consumers), wide: true, wrap: true },
        ]}
      />

      {asset.stale && (
        <div className="ast-banner" role="status">
          <Icon name="history_toggle_off" size={18} />
          <span>{t('staleBanner', { assets: (asset.staleBecause ?? []).join(', ') })}</span>
        </div>
      )}

      <section className="ast-section">
        <h2><InfoTip text={t('lineage.hint')} />{t('lineage.title')}</h2>
        <AssetLineageGraph graph={lineage} focus={asset.key} height={420} />
      </section>

      <section className="ast-section">
        <h2>{t('history.title')}</h2>
        {asset.history.length === 0 ? (
          <p className="mv-table-dim">{t('history.empty')}</p>
        ) : (
          <div className="mv-table-card">
            <div className="mv-table-scroll">
              <table className="mv-table">
                <thead>
                  <tr>
                    <th>{t('history.at')}</th>
                    <th>{t('facts.logicalDate')}</th>
                    <th>{t('columns.by')}</th>
                    <th>{t('columns.status')}</th>
                    <th>{t('facts.rows')}</th>
                  </tr>
                </thead>
                <tbody>
                  {asset.history.map(m => (
                    <tr key={m.id} className={`mv-table-row tone-${runStatusTone(m.runStatus)}`}>
                      <td><TimeCell value={m.materializedAt} /></td>
                      <td>{m.logicalDate ? formatDateTimeIntl(m.logicalDate) : <span className="mv-table-dim">—</span>}</td>
                      <td>
                        {m.workflowName ? <Link to={`/workflows/${m.workflowId}`}>{m.workflowName}</Link> : <span className="mv-table-dim">{t('deletedWorkflow')}</span>}
                        <Link to={`/workflow-runs/${m.runId}`} className="mv-table-muted" data-tour="assets.open-run">{t('run', { step: m.stepKey })}</Link>
                      </td>
                      <td><StatusCell status={runStatus(m.runStatus)} /></td>
                      <td>{m.rowCount != null ? formatNumber(m.rowCount) : <span className="mv-table-dim">—</span>}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <TableFooter totalCount={asset.history.length} noun={t('history.noun')} />
          </div>
        )}
      </section>
    </div>
  )
}
