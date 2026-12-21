/**
 * Routing rules of the workflow workspace, kept free of React so they can be tested.
 *
 * The workspace answers to the same addresses as the classic pages, so links and bookmarks
 * keep working whichever view a user picked:
 *   /workflows/:id            the canvas (edit mode)
 *   /workflows/:id/builder    the canvas (edit mode)
 *   /workflows/:id?mode=runs  runs mode; opens the newest run
 *   /workflows/:id/runs/:run  runs mode on that run
 */

/** The tabs of the dock under the canvas, in order: the last run first, as the canvas is edited after it. */
export const DOCK_TABS = ['lastRun', 'logs', 'problems', 'runs', 'triggers', 'versions']

/** The dock tab a classic link asks for (?tab=…); the detail page's other tabs open the last run. */
export function pickDockTab(tab) {
  return DOCK_TABS.includes(tab) ? tab : 'lastRun'
}

/** The run the "last run" tab shows: the newest that has started; one only scheduled has nothing to show yet. */
export function lastStartedRun(runs) {
  return (runs ?? []).find(run => run.startTime) ?? null
}

export function isRunsMode({ runId, mode }) {
  return !!runId || mode === 'runs'
}

export function workspacePaths(id) {
  return {
    edit: `/workflows/${id}/builder`,
    runs: `/workflows/${id}?mode=runs`,
    run: (runId) => `/workflows/${id}/runs/${runId}`,
  }
}

/** True when the page should be the classic one: the user's choice, or ?view=classic once. */
export function wantsClassic(viewMode, viewParam) {
  return viewMode === 'classic' || viewParam === 'classic'
}

const LEVEL_RANK = { trace: 0, verbose: 0, debug: 1, information: 2, info: 2, warning: 3, warn: 3, error: 4, critical: 5, fatal: 5 }

/** How severe a log level is, so "warnings and up" can be picked; an unknown level counts as information. */
export function logLevelRank(level) {
  return LEVEL_RANK[String(level ?? '').toLowerCase()] ?? 2
}

/** The logs of each step of a run on one time line, oldest first, each line carrying its step. */
/**
 * The engine's own lines for a run, one per thing that happened to a step: it started, finished (and by which port),
 * failed, was skipped or cancelled. Steps that run no job (a condition, a file read) have no other lines, so without
 * these a run made of them shows no logs at all. `label(key, values)` words a line.
 */
export function stepEventLines(stepRuns, label) {
  const lines = []

  for (const step of stepRuns ?? []) {
    const base = { stepId: step.workflowStepId, stepName: step.stepName ?? '', engine: true }

    if (step.startTime) lines.push({ ...base, timestamp: step.startTime, level: 'Information', message: label('started') })

    const end = step.endTime ?? step.startTime

    if (step.status === 2) lines.push({ ...base, timestamp: end, level: 'Information', message: step.port && step.port !== 'success' ? label('completedPort', { port: step.port }) : label('completed') })
    else if (step.status === 3) lines.push({ ...base, timestamp: end, level: 'Error', message: step.error || label('failed') })
    else if (step.status === 4) lines.push({ ...base, timestamp: end, level: 'Warning', message: step.error || label('skipped') })
    else if (step.status === 5) lines.push({ ...base, timestamp: end, level: 'Warning', message: step.error || label('cancelled') })
  }

  return lines.filter(line => line.timestamp)
}

export function mergeStepLogs(perStep) {
  return (perStep ?? [])
    .flatMap(step => (step.logs ?? []).map(line => ({ ...line, stepId: step.stepId ?? line.stepId, stepName: step.stepName ?? line.stepName })))
    .sort((a, b) => String(a.timestamp ?? '').localeCompare(String(b.timestamp ?? '')))
}

// Step statuses after which a step does not change any more: completed, failed, skipped, cancelled.
const FINAL_STEP_STATUS = new Set([2, 3, 4, 5])
const FINAL_RUN_STATUS = new Set([2, 3, 4, 5])

/** The steps of a run in the order they ran: by when they started (or ended), those that never ran last. */
export function revealOrder(stepRuns) {
  const at = step => String(step.startTime ?? step.endTime ?? '\uffff')

  return [...(stepRuns ?? [])].sort((a, b) => at(a).localeCompare(at(b)))
}

/**
 * One beat of a run's replay on the canvas. `shown` maps a step's id to the status the canvas shows; the next
 * step, in the order they ran, whose shown status lags behind the real one moves one stage on. A step that
 * finished between two reads of the run is shown running first, so even a run of one second can be followed
 * step by step. A skipped step needs no running stage. Returns the new map, or null when the canvas is caught up.
 */
export function revealStep(shown, stepRuns) {
  for (const step of revealOrder(stepRuns)) {
    const key = String(step.workflowStepId)
    const actual = step.status ?? 0
    const now = shown[key] ?? 0

    if (now === actual || actual === 0) continue

    const next = FINAL_STEP_STATUS.has(actual) && actual !== 4 && now !== 1 ? 1 : actual

    return { ...shown, [key]: next }
  }

  return null
}

/** The run as the replay shows it so far: steps not reached yet are pending, and the run goes on until they are. */
export function applyReveal(detail, shown) {
  if (!detail) return detail

  let lagging = false
  const stepRuns = (detail.stepRuns ?? []).map(step => {
    const status = shown[String(step.workflowStepId)] ?? 0

    if (status === (step.status ?? 0)) return step

    lagging = true

    return FINAL_STEP_STATUS.has(status) ? { ...step, status } : { ...step, status, endTime: null, error: null, outputData: null }
  })

  return { ...detail, stepRuns, ...(lagging && FINAL_RUN_STATUS.has(detail.status) ? { status: 1 } : {}) }
}
