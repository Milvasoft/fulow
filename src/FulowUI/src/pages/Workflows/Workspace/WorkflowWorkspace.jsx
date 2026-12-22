import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link, Navigate, useNavigate, useParams, useSearchParams } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import LogoLoader from '../../../components/LogoLoader'
import workflowService from '../../../services/workflowService'
import signalRService from '../../../services/signalRService'
import Icon from '../../../components/Icon'
import Modal from '../../../components/Modal'
import { useModal } from '../../../hooks/useModal'
import useRecordVisit from '../../../hooks/useRecordVisit'
import useLocalStorageState from '../../../hooks/useLocalStorageState'
import usePresence from '../../../hooks/usePresence'
import TriggerWorkflowModal from '../../../components/TriggerWorkflowModal'
import { triggerResultModal } from '../../../components/TriggerResult'
import { formatDate, formatDurationMs } from '../../../utils/dateUtils'
import { getApiErrorMessage } from '../../../utils/errorUtils'
import { reportToTour } from '../../../utils/tour'
import { userCan } from '../../../utils/permissions'
import WorkflowBuilder from '../WorkflowBuilder/WorkflowBuilder'
import WorkflowRunDetail from '../WorkflowRunDetail'
import WorkflowTriggers from '../WorkflowTriggers'
import VersionHistory from '../VersionHistory'
import WorkflowDiffView from '../WorkflowDiffView'
import BackfillModal from '../BackfillModal'
import BackfillPanel from '../BackfillPanel'
import { parseVersions } from '../workflowView'
import { RunStatusBadge } from '../WorkflowViewParts'
import { DOCK_TABS, applyReveal, isRunsMode, lastStartedRun, pickDockTab, revealStep, workspacePaths } from './workspace'
import LastRunPanel from './LastRunPanel'
import { ADD_TRIGGER_EVENT, RUN_STARTED_EVENT, DOCK_CLAIM_EVENT } from '../WorkflowBuilder/nodeDrag'
import ProblemsPanel from './ProblemsPanel'
import RunLogsPanel from './RunLogsPanel'
import useDataChanged from '../../../hooks/useDataChanged'
import '../WorkflowDetail.css'
import '../WorkflowView.css'
import './WorkflowWorkspace.css'

const REFRESH_SECONDS = 10

// While the last run is going, it is read this often: the canvas and the dock follow it.
const LIVE_POLL_MS = 1500
const FINAL_RUN_STATUS = new Set([2, 3, 4, 5])   // Completed, Failed, Cancelled, PartiallyCompleted
const RUNS_SHOWN = 30
// How long each beat of a run's replay on the canvas lasts: a step shown running, then its outcome.
const REVEAL_MS = 280
// A run just started is looked for in the run list this often until it shows up there, this many times.
const FIND_RUN_MS = 700
const FIND_RUN_TRIES = 40
const NOTHING_SHOWN = {}
// The dock tabs' names for guided tours; a tab that is also on the classic detail page has the same name there.
const DOCK_TAB_TOURS = {
  lastRun: 'workflow.last-run',
  logs: 'workflow.logs',
  problems: 'workflow.problems',
  runs: 'workflow.recent-runs',
  triggers: 'workflow.triggers',
  versions: 'workflow.versions',
}

/**
 * The run the canvas shows, replayed a step at a time when `animate` is on: a run started from this page is
 * followed live, and a step the engine finished between two reads is still seen running for a beat first.
 * A run picked from the list is shown as it is.
 */
function useRunReplay(detail, animate) {
  const [shown, setShown] = useState({ id: null, map: {} })
  const map = shown.id === detail?.id ? shown.map : NOTHING_SHOWN

  useEffect(() => {
    if (!animate || !detail) return undefined

    const next = revealStep(map, detail.stepRuns)
    if (!next) return undefined

    const timer = setTimeout(() => setShown({ id: detail.id, map: next }), REVEAL_MS)

    return () => clearTimeout(timer)
  }, [animate, detail, map])

  return animate ? applyReveal(detail, map) : detail
}

/**
 * The workspace: one screen for a workflow. The canvas edits it, the same place follows its
 * runs, and the dock under the canvas holds what used to be tabs of the detail page (runs,
 * triggers, versions). The pages it is made of are the classic ones, so everything they can
 * do is here too; this only puts them side by side.
 */
function WorkflowWorkspace() {
  const { t } = useTranslation('workflows')
  const { id, runId } = useParams()
  const navigate = useNavigate()
  const [searchParams, setSearchParams] = useSearchParams()
  const { modalProps, showConfirm, showError, showModal } = useModal()

  // A run's own address (/workflows/:id/runs/:run, or ?mode=runs) opens the canvas with that run in the dock's
  // Runs tab. The run picked there is ?run= on the canvas's address, so the canvas never reloads for it.
  const runsLink = isRunsMode({ runId, mode: searchParams.get('mode') })
  const paths = useMemo(() => workspacePaths(id), [id])
  const selectedRunId = searchParams.get('run')
  const runInDock = useCallback(runOf => `${paths.edit}?run=${runOf}`, [paths])

  const [workflow, setWorkflow] = useState(null)
  // The command palette lists the workflows opened last.
  useRecordVisit(id && workflow && { type: 'workflow', id, name: workflow.name, subtitle: workflow.description || '', url: `/workflows/${id}` })
  const [actionsSlot, setActionsSlot] = useState(null)
  const [runs, setRuns] = useState(null)
  const [dockOpen, setDockOpen] = useLocalStorageState('fulow.workspace.dock', true)
  const [dockTab, setDockTab] = useState(() => (searchParams.get('run') || runId || searchParams.get('mode') === 'runs') ? 'runs' : pickDockTab(searchParams.get('tab')))
  // What would stop the canvas from being published, as the builder reports it.
  const [problems, setProblems] = useState([])
  // The dock's height in pixels once the user dragged it; null keeps the default.
  const [dockHeight, setDockHeight] = useLocalStorageState('fulow.workspace.dockHeight', null)
  const [resizing, setResizing] = useState(false)
  const dockRef = useRef(null)
  const dragged = useRef(false)

  /**
   * Dragging the dock's tab row sizes it. It stays between a tab row plus a little content and the
   * canvas keeping some room; dragged almost down to the row it folds, and dragged up from folded it opens.
   * A press that does not move is a plain click, so the tabs and the arrow still work.
   */
  // The dock and a step's panel or the settings share the height; opening the dock closes them.
  const claimDock = () => window.dispatchEvent(new CustomEvent(DOCK_CLAIM_EVENT))

  // True while the dock is open but folded under a step's panel or the settings.
  const dockFolded = () => dockOpen && (dockRef.current?.getBoundingClientRect().height ?? 0) < 60

  const startDockResize = (event) => {
    if (event.button !== 0) return
    const dock = dockRef.current
    const main = dock?.parentElement
    if (!dock || !main) return

    const startY = event.clientY
    const startHeight = dock.getBoundingClientRect().height
    const maxHeight = main.getBoundingClientRect().height - 120
    dragged.current = false

    const onMove = (e) => {
      const delta = startY - e.clientY
      if (!dragged.current && Math.abs(delta) < 4) return
      if (!dragged.current) {
        dragged.current = true
        setResizing(true)
        if (delta > 0) claimDock()
      }
      const next = Math.round(Math.min(maxHeight, Math.max(0, startHeight + delta)))
      if (next < 90) {
        // Folded: it opens again at the height it had before this drag, not at the sliver it was dragged to.
        setDockOpen(false)
        setDockHeight(startHeight >= 90 ? Math.round(startHeight) : null)
      } else {
        setDockOpen(true)
        setDockHeight(next)
      }
    }

    const onUp = () => {
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', onUp)
      window.removeEventListener('pointercancel', onUp)
      setResizing(false)
      // A drag released over the row ends with a click, which swallowClickAfterDrag eats; released
      // elsewhere there is none, so the flag is cleared after the click would have come.
      setTimeout(() => { dragged.current = false }, 0)
    }

    window.addEventListener('pointermove', onMove)
    window.addEventListener('pointerup', onUp)
    window.addEventListener('pointercancel', onUp)
  }

  // The click that ends a drag must not also switch the tab or fold the dock.
  const swallowClickAfterDrag = (event) => {
    if (!dragged.current) return
    dragged.current = false
    event.stopPropagation()
    event.preventDefault()
  }
  const [showTrigger, setShowTrigger] = useState(false)
  const [showBackfill, setShowBackfill] = useState(false)
  const [backfillKey, setBackfillKey] = useState(0)
  // Bumped when the add-step panel asks for a new trigger: the triggers tab opens its form.
  const [triggerAdd, setTriggerAdd] = useState(0)

  useEffect(() => {
    const onAddTrigger = () => {
      setDockTab('triggers')
      setDockOpen(true)
      window.dispatchEvent(new CustomEvent(DOCK_CLAIM_EVENT))
      setTriggerAdd(n => n + 1)
    }
    window.addEventListener(ADD_TRIGGER_EVENT, onAddTrigger)

    return () => window.removeEventListener(ADD_TRIGGER_EVENT, onAddTrigger)
  }, [setDockOpen])
  // Bumped to load the builder again, e.g. after a version was restored into the draft.
  const [builderKey, setBuilderKey] = useState(0)

  // Links of the classic pages land here with ?tab=versions and the like: open that dock tab.
  const tabParam = searchParams.get('tab')
  useEffect(() => {
    if (!tabParam) return

    setDockTab(pickDockTab(tabParam))
    setDockOpen(true)
    setSearchParams(prev => {
      const next = new URLSearchParams(prev)
      next.delete('tab')

      return next
    }, { replace: true })
  }, [tabParam, setDockOpen, setSearchParams])

  // A run picked in the dock, or asked for by a link, opens in the Runs tab.
  useEffect(() => {
    if (!selectedRunId) return

    setDockTab('runs')
    setDockOpen(true)
    window.dispatchEvent(new CustomEvent(DOCK_CLAIM_EVENT))
  }, [selectedRunId, setDockOpen])

  const openRun = useCallback((runOf) => {
    setSearchParams(prev => {
      const next = new URLSearchParams(prev)
      if (runOf) next.set('run', runOf)
      else next.delete('run')

      return next
    })
  }, [setSearchParams])

  const loadWorkflow = useCallback(async () => {
    if (!id) return

    try {
      const response = await workflowService.getById(id)
      if (response?.isSuccess) setWorkflow(response.data)
    } catch (err) {
      console.error('Failed to load workflow:', err)
    }
  }, [id])

  const loadRuns = useCallback(async () => {
    if (!id) return

    try {
      const response = await workflowService.getRuns(id, { pageNumber: 1, rowCount: RUNS_SHOWN })
      setRuns(response?.data || [])
    } catch (err) {
      console.error('Failed to load runs:', err)
      setRuns(prev => prev ?? [])
    }
  }, [id])

  useDataChanged(() => { loadWorkflow(); loadRuns() })

  // The run started from this page: the canvas follows it to its end, however fast it is.
  const [watchedRunId, setWatchedRunId] = useState(null)

  // A test the builder started shows up in the runs, and on the canvas while it goes on. The dock stays as it is,
  // so the step panel of a tested step stays open for its output.
  useEffect(() => {
    const onRunStarted = (event) => {
      if (event.detail?.runId) setWatchedRunId(event.detail.runId)
      loadRuns()
    }
    window.addEventListener(RUN_STARTED_EVENT, onRunStarted)

    return () => window.removeEventListener(RUN_STARTED_EVENT, onRunStarted)
  }, [loadRuns])

  // The newest started run, read again and again until it ends. A run seen going on this page stays on the
  // canvas when it ends, so its outcome can be read there; an old one found on opening does not.
  const lastRun = lastStartedRun(runs)
  const lastRunId = lastRun?.id ?? null
  const lastRunStatus = lastRun?.status
  const [liveRun, setLiveRun] = useState(null)

  // A run just started is in the run list only once it has started: look again until it is there.
  useEffect(() => {
    if (!watchedRunId || lastRunId === watchedRunId) return undefined

    let tries = 0
    const timer = setInterval(() => {
      tries += 1
      if (tries > FIND_RUN_TRIES) clearInterval(timer)
      else loadRuns()
    }, FIND_RUN_MS)

    return () => clearInterval(timer)
  }, [watchedRunId, lastRunId, loadRuns])

  useEffect(() => {
    if (!lastRunId) {
      setLiveRun(null)
      return undefined
    }

    let active = true
    let timer

    const load = async () => {
      try {
        const detail = (await workflowService.getRunDetail(lastRunId))?.data ?? null
        if (!active) return

        setLiveRun(detail)

        if (detail && !FINAL_RUN_STATUS.has(detail.status)) {
          setWatchedRunId(lastRunId)
          timer = setTimeout(() => { load(); loadRuns() }, LIVE_POLL_MS)
        }
      } catch {
        if (active) timer = setTimeout(load, LIVE_POLL_MS * 2)
      }
    }

    load()

    // The engine says when a run of this workflow changed: read it then, not only on the next poll.
    let soon
    const offRun = signalRService.on('WorkflowRunUpdated', update => {
      if (update?.workflowId !== id) return
      clearTimeout(soon)
      soon = setTimeout(() => {
        if (update.runId === lastRunId) {
          clearTimeout(timer)
          load()
        } else loadRuns()
      }, 150)
    })
    signalRService.connect().catch(() => { /* polling still follows the run */ })

    return () => {
      active = false
      clearTimeout(timer)
      clearTimeout(soon)
      offRun()
    }
  }, [id, lastRunId, lastRunStatus, loadRuns])

  // The run picked in the dock, read again while it goes on.
  const [pickedRun, setPickedRun] = useState(null)

  useEffect(() => {
    if (!selectedRunId) {
      setPickedRun(null)
      return undefined
    }

    let active = true
    let timer

    const load = async () => {
      try {
        const detail = (await workflowService.getRunDetail(selectedRunId))?.data ?? null
        if (!active) return

        setPickedRun(detail)
        if (detail && !FINAL_RUN_STATUS.has(detail.status)) timer = setTimeout(load, LIVE_POLL_MS)
      } catch {
        if (active) timer = setTimeout(load, LIVE_POLL_MS * 2)
      }
    }

    load()

    return () => {
      active = false
      clearTimeout(timer)
    }
  }, [selectedRunId])

  // The canvas shows the run picked in the dock, else the run started from this page.
  const followed = selectedRunId
    ? (pickedRun?.id === selectedRunId ? pickedRun : null)
    : (liveRun && liveRun.id === watchedRunId ? liveRun : null)
  const runOverlay = useRunReplay(followed, !!followed && followed.id === watchedRunId)

  // The dock's content fades out as it folds, as it came in.
  const [shownDockTab, dockLeaving] = usePresence(dockOpen ? dockTab : null, 200)

  useEffect(() => {
    setWorkflow(null)
    setRuns(null)
    loadWorkflow()
    loadRuns()

    const timer = setInterval(() => {
      loadWorkflow()
      loadRuns()
    }, REFRESH_SECONDS * 1000)

    return () => clearInterval(timer)
  }, [loadWorkflow, loadRuns])

  // A run's own address lands on the canvas, with the run (or the run list) open in the dock.
  if (id && runsLink) return <Navigate to={runId ? runInDock(runId) : `${paths.edit}?tab=runs`} replace />

  const compareVersion = async (version) => {
    try {
      const diff = (await workflowService.diff(id, String(version), 'published')).data
      await showModal({ title: t('detail.compare.title', { from: version, to: workflow.version }), message: <WorkflowDiffView diff={diff} />, type: 'info', className: 'wfd-diff-modal' })
    } catch (err) {
      await showError(getApiErrorMessage(err, t('detail.compare.failed')))
    }
  }

  const restoreVersion = async (version) => {
    const confirmed = await showConfirm(
      t(workflow.draft ? 'detail.restore.confirmReplace' : 'detail.restore.confirm', { version, current: workflow.version }),
      t('detail.restore.title'),
      t('detail.restore.action'),
      t('common:actions.cancel')
    )

    if (!confirmed) return

    try {
      await workflowService.restore(id, version)
      reportToTour('workflow version restored')
      await loadWorkflow()
      setBuilderKey(k => k + 1)
    } catch (err) {
      await showError(getApiErrorMessage(err, t('detail.restore.failed')))
    }
  }

  const versions = workflow ? parseVersions(workflow.workflowVersions).filter(v => v.version) : []
  const canTrigger = !!workflow && userCan('WorkflowManagement.Trigger')

  const dockBody = () => {
    if (dockTab === 'lastRun') return <LastRunPanel run={lastRun} detail={liveRun?.id === lastRunId ? liveRun : null} runPath={runInDock} />
    if (dockTab === 'logs') return <RunLogsPanel run={lastRun} detail={liveRun?.id === lastRunId ? liveRun : null} runPath={runInDock} />
    if (dockTab === 'problems') return <ProblemsPanel problems={problems} />

    if (dockTab === 'runs' && selectedRunId) {
      const index = runs?.findIndex(run => run.id === selectedRunId) ?? -1
      const newer = index > 0 ? runs[index - 1] : null
      const older = index >= 0 && index < runs.length - 1 ? runs[index + 1] : null

      return (
        <div className="wsx-dock-run">
          <div className="wsx-dock-run-bar">
            <button type="button" className="wsx-dock-back" data-tour="workflow.runs-back" onClick={() => openRun(null)}>
              <Icon name="arrow_back" size={16} /> {t('workspace.dock.allRuns')}
            </button>
            <span className="wsx-dock-run-nav">
              <button type="button" className="wsx-icon-btn wsx-icon-btn--sm" disabled={!newer} onClick={() => openRun(newer.id)}
                title={t('workspace.dock.newerRun')} aria-label={t('workspace.dock.newerRun')}>
                <Icon name="chevron_left" size={18} />
              </button>
              {index >= 0 && <span className="wsx-dim">{t('workspace.dock.runPosition', { at: index + 1, of: runs.length })}</span>}
              <button type="button" className="wsx-icon-btn wsx-icon-btn--sm" disabled={!older} onClick={() => openRun(older.id)}
                title={t('workspace.dock.olderRun')} aria-label={t('workspace.dock.olderRun')}>
                <Icon name="chevron_right" size={18} />
              </button>
            </span>
          </div>
          <WorkflowRunDetail key={selectedRunId} embedded runId={selectedRunId} onOpenRun={(newRunId) => { setWatchedRunId(newRunId); openRun(newRunId); loadRuns() }} />
        </div>
      )
    }

    if (dockTab === 'runs') {
      if (runs === null) return <LogoLoader label={t('detail.runs.loading')} />
      if (runs.length === 0) return <div className="wsx-empty">{t('detail.runs.empty')}</div>

      return (
        <>
        {id && <BackfillPanel workflowId={id} refreshKey={backfillKey} onChanged={() => loadRuns()} confirm={showConfirm} showError={showError} />}
        <table className="wv-table wsx-table">
          <thead>
            <tr>
              <th>{t('workspace.dock.run')}</th>
              <th>{t('workspace.dock.status')}</th>
              <th>{t('workspace.dock.started')}</th>
              <th>{t('workspace.dock.duration')}</th>
              <th>{t('workspace.dock.version')}</th>
            </tr>
          </thead>
          <tbody>
            {runs.map(run => (
              <tr key={run.id} className="is-clickable" onClick={() => openRun(run.id)}>
                <td>
                  <Link to={runInDock(run.id)} className="wsx-mono" onClick={e => e.stopPropagation()}>{run.id.substring(0, 8)}</Link>
                  <span className="wsx-dim"> · {run.triggerReason || t('detail.runs.noReason')}</span>
                </td>
                <td><RunStatusBadge status={run.status} /></td>
                <td>{run.startTime ? formatDate(run.startTime) : run.scheduledAt ? formatDate(run.scheduledAt) : '—'}</td>
                <td>{run.durationMs ? formatDurationMs(run.durationMs) : '—'}</td>
                <td className="wsx-mono">v{run.workflowVersion}</td>
              </tr>
            ))}
          </tbody>
        </table>
        </>
      )
    }

    if (dockTab === 'triggers') return <WorkflowTriggers workflowId={id} showConfirm={showConfirm} showError={showError} addRequest={triggerAdd} />

    if (!workflow) return <LogoLoader label={t('detail.runs.loading')} />

    return (
      <>
        <p className="wsx-dock-note">{t('workspace.dock.versionsNote', { version: workflow.version })}</p>
        <VersionHistory versions={workflow.workflowVersions} onCompare={compareVersion} onRestore={restoreVersion} />
      </>
    )
  }

  const tabCount = { runs: runs?.length ?? null, versions: workflow ? versions.length + 1 : null, problems: problems.length || null }

  return (
    <div className="wsx">
      <header className="wsx-top">
        <Link to="/workflows" className="wsx-icon-btn" title={t('workspace.allWorkflows')} aria-label={t('workspace.allWorkflows')}>
          <Icon name="arrow_back" size={20} />
        </Link>
        <div className="wsx-title">
          <Icon name="account_tree" size={18} />
          <span className="wsx-name">{id ? (workflow?.name ?? '…') : t('workspace.newWorkflow')}</span>
          {workflow && <span className="wv-badge is-accent">v{workflow.version}</span>}
          {workflow?.draft && <span className="wv-badge is-accent is-dashed">{t('detail.draft')}</span>}
          {workflow && !workflow.isActive && <span className="wv-badge is-idle">{t('workspace.inactive')}</span>}
        </div>

        {/* The builder's actions come here: one row above the canvas, not two. */}
        <div className="wsx-top-actions" ref={setActionsSlot} />

        <div className="wsx-top-right">
          {canTrigger && (
            <button type="button" className="dtl-btn dtl-btn--secondary dtl-btn--sm" data-tour="workflow.backfill" aria-haspopup="dialog"
              onClick={() => setShowBackfill(true)} disabled={!workflow.isActive} title={t('backfill.buttonTitle')}>
              <Icon name="history" size={18} /> {t('backfill.button')}
            </button>
          )}
          {canTrigger && (
            <button type="button" className="dtl-btn dtl-btn--primary dtl-btn--sm" data-tour="workflow.run" onClick={() => setShowTrigger(true)}>
              <Icon name="play_arrow" size={18} /> {t('workspace.run')}
            </button>
          )}
        </div>
      </header>

      <main className="wsx-main">
        <div className="wsx-stage">
          <WorkflowBuilder key={`${id ?? 'new'}:${builderKey}`} embedded onProblemsChange={setProblems} runOverlay={runOverlay} toolbarSlot={actionsSlot} runPath={id ? runInDock : null} />
        </div>

        {id && (
          <section
            ref={dockRef}
            className={'wsx-dock' + (dockOpen ? ' is-open' : '') + (resizing ? ' is-resizing' : '')}
            style={dockHeight ? { '--wsx-dock-h': `${dockHeight}px` } : undefined}
            aria-label={t('workspace.dock.label')}
          >
            <div className="wsx-dock-tabs" role="tablist" onPointerDown={startDockResize} onClickCapture={swallowClickAfterDrag}>
              {DOCK_TABS.map(key => (
                <button
                  key={key}
                  type="button"
                  role="tab"
                  data-tour={DOCK_TAB_TOURS[key]}
                  aria-selected={dockOpen && dockTab === key}
                  className={dockOpen && dockTab === key ? 'is-on' : ''}
                  onClick={() => {
                    setDockTab(key)
                    setDockOpen(true)
                    claimDock()
                  }}
                >
                  {t(`workspace.dock.${key}`)}
                  {tabCount[key] != null && <span className={'wsx-count' + (key === 'problems' ? ' wsx-count--warn' : '')}>{tabCount[key]}</span>}
                </button>
              ))}
              <button
                type="button"
                className="wsx-icon-btn wsx-icon-btn--sm wsx-dock-toggle"
                onClick={() => {
                  if (!dockOpen || dockFolded()) {
                    setDockOpen(true)
                    claimDock()
                  } else setDockOpen(false)
                }}
                title={t(dockOpen ? 'workspace.dock.collapse' : 'workspace.dock.expand')}
                aria-label={t(dockOpen ? 'workspace.dock.collapse' : 'workspace.dock.expand')}
                aria-expanded={dockOpen}
              >
                <Icon name="expand_more" size={18} />
              </button>
            </div>
            {shownDockTab && <div key={shownDockTab} className={'wsx-dock-body' + (dockLeaving ? ' is-leaving' : '')} role="tabpanel" inert={dockLeaving || undefined}>{dockBody()}</div>}
          </section>
        )}
      </main>

      {showBackfill && workflow && (
        <BackfillModal
          workflow={workflow}
          onClose={() => setShowBackfill(false)}
          onStarted={() => {
            setShowBackfill(false)
            setBackfillKey(k => k + 1)
            loadRuns()
            openRun(null)
            setDockTab('runs')
            setDockOpen(true)
            claimDock()
          }}
        />
      )}

      {showTrigger && workflow && (
        <TriggerWorkflowModal
          workflow={workflow}
          onClose={(errMsg) => {
            setShowTrigger(false)
            if (errMsg) showError(errMsg)
          }}
          onSuccess={(newRunId, executeAt) => {
            setShowTrigger(false)
            // A run scheduled for later is only confirmed; one that starts now is followed on the canvas at once,
            // with the dock on the last run, instead of a dialog in front of it.
            if (executeAt) {
              showModal(triggerResultModal({
                title: t('triggerResult.scheduled', { date: formatDate(executeAt) }),
                label: t('triggerResult.runId'),
                id: newRunId,
                goToLabel: t('triggerResult.goToRun'),
                to: runInDock(newRunId),
                navigate,
              }))
            } else if (newRunId) {
              setWatchedRunId(newRunId)
              openRun(null)
              setDockTab('lastRun')
              setDockOpen(true)
              claimDock()
            }
            loadRuns()
          }}
        />
      )}

      <Modal {...modalProps} />
    </div>
  )
}

export default WorkflowWorkspace
