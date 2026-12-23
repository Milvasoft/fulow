import { useCallback, useEffect, useMemo, useState } from 'react'
import { Link, useNavigate } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import workflowService from '../../services/workflowService'
import Icon from '../../components/Icon'
import InfoTip from '../../components/InfoTip'
import { SkeletonTable } from '../../components/Skeleton'
import { ListHeader, ListSearch, ListToolbar, SegmentedFilter, ToolbarEnd } from '../../components/ListPage'
import { StatusCell, TableFooter, TimeCell } from '../../components/TableParts'
import { getApiErrorMessage } from '../../utils/errorUtils'
import { formatDateTimeIntl } from '../../i18n/format'
import useDataChanged from '../../hooks/useDataChanged'
import AssetLineageGraph from './AssetLineageGraph'
import { assetCounts, assetPath, filterAssets, runStatusIcon, runStatusTone } from './assetHelpers'
import '../UserManagement/RoleList.css'
import './Assets.css'

/**
 * The data assets of the project: the tables, files and models that workflow steps read and write, when each was last
 * refreshed and by which run, which are stale, and how they connect.
 */
export default function AssetList() {
  const { t } = useTranslation('assets')
  const navigate = useNavigate()
  const [assets, setAssets] = useState([])
  const [lineage, setLineage] = useState(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState(null)
  const [search, setSearch] = useState('')
  const [staleOnly, setStaleOnly] = useState(false)
  const [view, setView] = useState('table')

  const load = useCallback(async (showLoading = false) => {
    try {
      if (showLoading) setLoading(true)
      setError(null)

      const response = await workflowService.getAssets()
      setAssets(response?.data ?? [])
    } catch (err) {
      setError(getApiErrorMessage(err, t('errors.load')))
    } finally {
      if (showLoading) setLoading(false)
    }
  }, [t])

  const loadLineage = useCallback(async () => {
    try {
      const response = await workflowService.getAssetLineage()
      setLineage(response?.data ?? { nodes: [], edges: [] })
    } catch (err) {
      setError(getApiErrorMessage(err, t('errors.load')))
    }
  }, [t])

  useEffect(() => { load(true) }, [load])
  useEffect(() => { if (view === 'lineage') loadLineage() }, [view, loadLineage])

  useDataChanged(() => { load(); if (view === 'lineage') loadLineage() })

  const shown = useMemo(() => filterAssets(assets, { search, staleOnly }), [assets, search, staleOnly])
  const counts = useMemo(() => assetCounts(assets), [assets])

  const runStatus = (status) => status && { label: t(`runStatus.${status}`, status), tone: runStatusTone(status), icon: runStatusIcon(status) }

  return (
    <div className="page role-list ast-page">
      <ListHeader
        icon="dataset"
        title={t('title')}
        meta={<>
          <span>{t('total', { count: counts.total })}</span>
          {counts.stale > 0 && <span className="ast-meta-stale">{t('staleCount', { count: counts.stale })}</span>}
        </>}
      />

      {loading ? (
        <SkeletonTable rows={8} columns={5} />
      ) : error ? (
        <div className="error" role="alert">{error}</div>
      ) : assets.length === 0 ? (
        <div className="empty-state-card">
          <div className="empty-icon"><Icon name="dataset" size={64} /></div>
          <h3>{t('empty.title')}</h3>
          <p>{t('empty.text')}</p>
          <Link className="empty-action-btn" to="/workflows">{t('empty.action')}</Link>
        </div>
      ) : (
        <>
          <ListToolbar>
            {view === 'table' && (
              <>
                <span data-tour="assets.search"><ListSearch value={search} onChange={setSearch} placeholder={t('search')} /></span>
                <button type="button" className={'lp-btn' + (staleOnly ? ' has-value' : '')} aria-pressed={staleOnly} data-tour="assets.stale-only" onClick={() => setStaleOnly(s => !s)}>
                  <Icon name="history_toggle_off" size={16} />
                  {t('staleOnly')}
                </button>
              </>
            )}
            <ToolbarEnd>
              <span data-tour="assets.view">
                <SegmentedFilter
                  label={t('view.label')}
                  value={view}
                  onChange={setView}
                  options={[{ value: 'table', label: t('view.table'), icon: 'table_rows' }, { value: 'lineage', label: t('view.lineage'), icon: 'hub' }]}
                />
              </span>
            </ToolbarEnd>
          </ListToolbar>

          {view === 'lineage' ? (
            lineage ? <AssetLineageGraph graph={lineage} height={620} /> : <SkeletonTable rows={6} columns={3} />
          ) : (
            <div className="mv-table-card">
              <div className="mv-table-scroll">
                <table className="mv-table">
                  <thead>
                    <tr>
                      <th>{t('columns.key')}</th>
                      <th>{t('columns.refreshed')}</th>
                      <th>{t('columns.by')}</th>
                      <th>{t('columns.status')}</th>
                      <th><InfoTip text={t('staleHint')} />{t('columns.freshness')}</th>
                    </tr>
                  </thead>
                  <tbody>
                    {shown.length === 0 && (
                      <tr><td colSpan={5} className="mv-table-empty"><p>{t('noMatch')}</p></td></tr>
                    )}
                    {shown.map(asset => {
                      const last = asset.lastMaterialization

                      return (
                        <tr key={asset.key} className={`mv-table-row is-clickable tone-${last ? runStatusTone(last.runStatus) : 'idle'}`} onClick={() => navigate(assetPath(asset.key))}>
                          <td>
                            <Link to={assetPath(asset.key)} className="mv-table-primary ast-key" data-tour="assets.open" onClick={e => e.stopPropagation()}>{asset.key}</Link>
                            <span className="mv-table-muted">{t('steps', { writers: asset.producers?.length ?? 0, readers: asset.consumers?.length ?? 0 })}</span>
                          </td>
                          <td>
                            <TimeCell value={last?.at} placeholder={t('never')} />
                            {last?.logicalDate && <span className="mv-table-muted">{t('logicalDate', { date: formatDateTimeIntl(last.logicalDate) })}</span>}
                          </td>
                          <td>
                            {last ? (
                              <>
                                {last.workflowName
                                  ? <Link to={`/workflows/${last.workflowId}`} onClick={e => e.stopPropagation()}>{last.workflowName}</Link>
                                  : <span className="mv-table-dim">{t('deletedWorkflow')}</span>}
                                <Link to={`/workflow-runs/${last.runId}`} className="mv-table-muted" onClick={e => e.stopPropagation()}>{t('run', { step: last.stepKey })}</Link>
                              </>
                            ) : <span className="mv-table-dim">—</span>}
                          </td>
                          <td><StatusCell status={runStatus(last?.runStatus)} /></td>
                          <td>
                            {asset.stale
                              ? <span className="ast-stale" title={t('staleBecause', { assets: (asset.staleBecause ?? []).join(', ') })}>{t('stale')}</span>
                              : last ? <span className="ast-fresh">{t('fresh')}</span> : <span className="mv-table-dim">—</span>}
                          </td>
                        </tr>
                      )
                    })}
                  </tbody>
                </table>
              </div>

              <TableFooter totalCount={shown.length} noun={t('noun')} />
            </div>
          )}
        </>
      )}
    </div>
  )
}
