import { useState, useEffect, useCallback, useMemo, useRef } from 'react'
import { useNavigate } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import dashboardService from '../../services/dashboardService'
import Icon from '../../components/Icon'
import AutoRefreshIndicator from '../../components/AutoRefreshIndicator'
import Figures from '../../components/Figures'
import { ListHeader } from '../../components/ListPage'
import { SkeletonDashboard } from '../../components/Skeleton'
import { t as translate } from '../../i18n'
import { formatList, formatNumber } from '../../i18n/format'
import SystemMap from './SystemMap'
import useDataChanged from '../../hooks/useDataChanged'
import './Dashboard.css'

 

/**
 * Dashboard - redesign.
 *
 * Prefixed `mvd-`, stylesheet not imported globally. `pages/Dashboard.jsx` is untouched;
 * the route is one line in `App.jsx`.
 *
 * A dashboard exists to answer one question - "is today normal, and if not, where do I
 * look?" - and the page it replaces could not answer either half. Four things were wrong,
 * and the first is not a design problem but a correctness one.
 *
 * 1. THE NUMBERS DID NOT SAY WHAT PERIOD THEY COVERED. "Last 7 days" appeared on two
 *    cards out of eight; the four headline figures at the top carried no window at all,
 *    and one of them - total executions - was all-time while the one beside it was
 *    seven days. Two numbers of different periods, the same size, side by side, is not a
 *    layout flaw; it is a number that means something other than what it appears to mean.
 *    The period is now stated once, at the top, and anything that does not follow it is
 *    labelled where it stands.
 *
 * 2. THE OUTCOMES DID NOT ADD UP. The status grid showed queued, failed, running and
 *    cancelled - and left out completed, which is nearly always the largest of them, and
 *    timed out, which the API sends and nothing displayed. Four numbers that are parts of
 *    a whole, with two parts missing and no whole shown. They are now one bar: every
 *    outcome, in proportion, adding to the total the success rate is a percentage of.
 *
 * 3. HEALTH WAS SAID TWICE, a strip at the top and a list at the bottom. The verdict and
 *    the checks it rests on are one panel now, beside the outcomes, in the first screen.
 *
 * 4. ONLY FOUR TILES WERE CLICKABLE. A dashboard is a table of contents for the rest of
 *    the app; a figure that identifies a problem should take you to the list of them.
 *    Every outcome segment, the health strip and the worker tile now navigate.
 */

/* The window the API reports over is stated on screen in one place: the dashboard:period
   keys. If it ever changes, the label changes with it. */

/*
 * Execution outcomes, in the order they are stacked.
 *
 * Order is finished-and-fine, finished-and-not, then still-going: the eye reads the bar
 * left to right and the interesting part - anything that is not "completed" - starts at
 * the boundary rather than being scattered through it.
 */
const OUTCOMES = [
  { key: 'completedJobs', status: 2, labelKey: 'outcomes.completed', tone: 'success' },
  { key: 'failedJobs', status: 3, labelKey: 'outcomes.failed', tone: 'danger' },
  { key: 'timedOutJobs', status: 5, labelKey: 'outcomes.timedOut', tone: 'warning' },
  { key: 'cancelledJobs', status: 4, labelKey: 'outcomes.cancelled', tone: 'idle' },
  { key: 'runningJobs', status: 1, labelKey: 'outcomes.running', tone: 'active' },
  { key: 'queuedJobs', status: 0, labelKey: 'outcomes.queued', tone: 'queued' },
]

const HEALTH = {
  Healthy: { tone: 'success', icon: 'check_circle' },
  Degraded: { tone: 'warning', icon: 'warning' },
  Unhealthy: { tone: 'danger', icon: 'error' },
  Unknown: { tone: 'idle', icon: 'help' },
}

const healthOf = (status) => HEALTH[status] || HEALTH.Unknown

/** A health status the API sends (Healthy, Degraded ...), translated; an unknown value as it is. */
const healthLabel = (status) => translate(`dashboard:health.status.${status || 'Unknown'}`, { defaultValue: status || 'Unknown' })

/** Which icon stands for a health check, guessed from its name and tags. */
function checkIcon(name = '', tags) {
  const haystack = `${name} ${(tags || []).join(' ')}`.toLowerCase()

  if (/postgres|database|sql/.test(haystack)) return 'database'
  if (/redis|cache/.test(haystack)) return 'bolt'
  if (/rabbit|kafka|mq|messaging/.test(haystack)) return 'message'
  if (/disk|storage/.test(haystack)) return 'save'
  if (/memory|ram/.test(haystack)) return 'memory'
  if (/http|api|url/.test(haystack)) return 'public'

  return 'build'
}

/* ── Formatting ──────────────────────────────────────────────────────────── */

/** Compact for headline figures: 1.2K rather than 1,214. The exact value goes in a title. */
function compact(value) {
  const n = Number(value)

  if (!Number.isFinite(n)) return formatNumber(0)
  if (n >= 1e4) return formatNumber(n, { notation: 'compact', minimumFractionDigits: 1, maximumFractionDigits: 1 })

  return formatNumber(n)
}

const exact = (value) => formatNumber(Number(value ?? 0))

/** A number with exactly the given fraction digits, in the chosen language. */
const fixed = (value, digits) => formatNumber(value, { minimumFractionDigits: digits, maximumFractionDigits: digits })

/** A value given in percent (12.5 = 12.5%), with exactly the given fraction digits. */
const percent = (value, digits) => formatNumber(Number(value) / 100, { style: 'percent', minimumFractionDigits: digits, maximumFractionDigits: digits })

/**
 * The API sends the average as a .NET TimeSpan string, or occasionally as a number of
 * milliseconds. Both are handled, and the result stops at two units - a dashboard figure
 * is glanced at, and "1m 4s" is glanced at where "00:01:04.2381000" is not.
 */
function formatDuration(duration) {
  if (duration == null || duration === '') return '—'

  let ms

  if (typeof duration === 'string' && duration.includes(':')) {
    const [h, m, rest] = duration.split(':')
    const [s, frac] = (rest || '0').split('.')

    ms = (parseInt(h, 10) * 3600 + parseInt(m, 10) * 60 + parseInt(s, 10)) * 1000
      + (frac ? parseFloat(`0.${frac}`) * 1000 : 0)
  } else {
    ms = typeof duration === 'number' ? duration : parseFloat(duration)
  }

  if (!Number.isFinite(ms)) return '—'

  if (ms < 1) return translate('dashboard:units.us', { value: fixed(ms * 1000, 0) })
  if (ms < 1000) return translate('common:time.units.ms', { count: Math.round(ms) })
  if (ms < 60000) return translate('common:time.units.sDecimal', { value: fixed(ms / 1000, 1) })

  return translate('dashboard:units.minutesSeconds', {
    minutes: translate('common:time.units.m', { count: Math.floor(ms / 60000) }),
    seconds: translate('common:time.units.s', { count: Math.round((ms % 60000) / 1000) }),
  })
}

/* ── Pieces ──────────────────────────────────────────────────────────────── */

/**
 * The outcome bar.
 *
 * Segments are widths in proportion to their counts, with one rule: a non-zero outcome is
 * never drawn narrower than a hairline. Three failures out of two hundred thousand is
 * mathematically invisible and is the single most important thing on the page, so it gets
 * a sliver rather than nothing.
 */
function OutcomeBar({ counts, total, onSelect }) {
  const { t } = useTranslation('dashboard')

  if (!total) {
    return <div className="mvd-bar is-empty">{t('outcomes.empty')}</div>
  }

  return (
    <div className="mvd-bar" role="img" aria-label={t('outcomes.ariaLabel')}>
      {OUTCOMES.map(outcome => {
        const count = counts[outcome.key] || 0

        if (count === 0) return null

        return (
          <button
            key={outcome.key}
            type="button"
            className={`mvd-bar-seg tone-${outcome.tone}`}
            style={{ flexGrow: count, minWidth: '3px' }}
            title={t('outcomes.segmentTitle', { label: t(outcome.labelKey), value: exact(count), share: percent((count / total) * 100, 1) })}
            onClick={() => onSelect(outcome.status)}
            aria-label={t('outcomes.segmentAria', { label: t(outcome.labelKey), value: exact(count) })}
          />
        )
      })}
    </div>
  )
}

/* ── Page ────────────────────────────────────────────────────────────────── */

function Dashboard() {
  const navigate = useNavigate()
  const { t } = useTranslation('dashboard')

  const [stats, setStats] = useState(null)
  const [checks, setChecks] = useState([])
  const [overall, setOverall] = useState('Unknown')
  const [loading, setLoading] = useState(true)
  const [lastRefresh, setLastRefresh] = useState(null)

  const [autoRefresh, setAutoRefresh] = useState(() => {
    const saved = localStorage.getItem('dashboard_autoRefresh')

    return saved !== null ? saved === 'true' : true
  })

  // When the last load finished. The system map refreshes every 3 s while it is live; the
  // 10 s timer below skips a round it has already covered.
  const lastLoadAt = useRef(0)

  const load = useCallback(async () => {
    const [statsResponse, healthResponse] = await Promise.all([
      dashboardService.getStatistics().catch(err => {
        console.error('Dashboard statistics failed:', err)

        return { data: null }
      }),
      dashboardService.getHealthChecks().catch(err => {
        // A failing health endpoint still answers - with the failure - so its body is
        // used rather than discarded.
        console.error('Health checks failed:', err)

        return err.response?.data
      }),
    ])

    const statsData = statsResponse?.data?.data || statsResponse?.data

    if (statsData) setStats(statsData)

    if (healthResponse) {
      setChecks(healthResponse.checks || [])
      setOverall(healthResponse.status || 'Unknown')
    }

    lastLoadAt.current = Date.now()
    setLastRefresh(new Date())
  }, [])

  useDataChanged(() => load())

  useEffect(() => {
    let cancelled = false

    load().finally(() => { if (!cancelled) setLoading(false) })

    return () => { cancelled = true }
  }, [load])

  useEffect(() => {
    if (!autoRefresh) return

    const timer = setInterval(() => {
      if (Date.now() - lastLoadAt.current >= 9000) load()
    }, 10000)

    return () => clearInterval(timer)
  }, [autoRefresh, load])

  /*
   * The period total is the outcomes added up, not `totalExecutions` - that field is
   * all-time, and dividing a seven-day count by an all-time total is where a success rate
   * quietly becomes meaningless.
   */
  const periodTotal = useMemo(
    () => (stats ? OUTCOMES.reduce((sum, o) => sum + (stats[o.key] || 0), 0) : 0),
    [stats]
  )

  const failing = useMemo(
    () => checks.filter(check => check.status && check.status !== 'Healthy'),
    [checks]
  )

  if (loading) return <SkeletonDashboard />

  const health = healthOf(overall)
  const utilisation = stats?.workerUtilization || 0
  const goToStatus = (status) => navigate('/executions', { state: { filterByStatus: status } })

  return (
    <div className="page mvd-page">
      <ListHeader
        title={t('title')}
        // The window every figure below is measured over, unless it says otherwise.
        meta={<span>{t('period.title')}</span>}
        actions={
          <AutoRefreshIndicator
            enabled={autoRefresh}
            onToggle={() => {
              const next = !autoRefresh

              setAutoRefresh(next)
              localStorage.setItem('dashboard_autoRefresh', String(next))
            }}
            lastRefreshTime={lastRefresh}
            intervalSeconds={10}
          />
        }
      />

      {/* What happened to everything that ran, and beside it whether the system is up. */}
      <div className="mvd-top">
        <section className="mvd-outcomes">
          <p className="mvd-rate">
            <span className="mvd-rate-value">{percent(stats?.successRate || 0, 1)}</span>
            <span className="mvd-rate-label">
              {t('rate.label', { count: periodTotal, total: exact(periodTotal), period: t('period.inline') })}
            </span>
          </p>

          <OutcomeBar counts={stats || {}} total={periodTotal} onSelect={goToStatus} />

          {/* The legend is the numbers: every outcome the API reports, in one place each time. */}
          <div className="mvd-legend">
            {OUTCOMES.map(outcome => {
              const count = stats?.[outcome.key] || 0
              const share = periodTotal ? (count / periodTotal) * 100 : 0

              return (
                <button
                  key={outcome.key}
                  type="button"
                  className={`mvd-legend-item tone-${outcome.tone}` + (count === 0 ? ' is-zero' : '')}
                  onClick={() => goToStatus(outcome.status)}
                >
                  <span className="mvd-legend-label"><span className="mvd-dot" />{t(outcome.labelKey)}</span>
                  <span className="mvd-legend-value" title={exact(count)}>{compact(count)}</span>
                  <span className="mvd-legend-share">{percent(share, 1)}</span>
                </button>
              )
            })}
          </div>
        </section>

        <section className={`mvd-health tone-${health.tone}`} aria-label={t('checks.title')}>
          <button type="button" className="mvd-health-head" data-tour="dashboard.health" onClick={() => navigate('/admin')}>
            <Icon name={health.icon} size={20} />
            <span className="mvd-health-text">
              <strong>
                {failing.length > 0
                  ? t('health.failing', { count: checks.length, failing: failing.length })
                  : checks.length > 0
                    ? t('health.allPassing', { count: checks.length })
                    : t('health.none')}
              </strong>
              <span>
                {failing.length === 0
                  ? t('health.allResponding')
                  : formatList(failing.map(check => check.name))}
              </span>
            </span>
            <Icon name="chevron_right" size={18} />
          </button>

          {checks.length > 0 && (
            <ul className="mvd-check-list">
              {checks.map((check, index) => {
                const tone = healthOf(check.status).tone

                return (
                  <li className={`mvd-check tone-${tone}`} key={check.name || index}>
                    <Icon name={checkIcon(check.name, check.tags)} size={16} />
                    <span className="mvd-check-name">{check.name}</span>
                    <span className="mvd-check-duration">{formatDuration(check.duration)}</span>
                    <span className={`mv-status tone-${tone}`}>
                      <Icon name={healthOf(check.status).icon} size={14} />
                      {healthLabel(check.status)}
                    </span>
                  </li>
                )
              })}
            </ul>
          )}
        </section>
      </div>

      {/* Single figures. Each states its own period, because two of them do not follow the page's. */}
      <Figures
        items={[
          {
            key: 'throughput',
            label: t('tiles.throughput.label'),
            scope: t('period.inline'),
            value: fixed(stats?.executionsPerMinute || 0, 1),
            title: t('tiles.throughput.perSecond', { value: fixed(stats?.executionsPerSecond || 0, 2) }),
            foot: stats?.peakExecutionsPerMinute
              ? t('tiles.throughput.peak', { value: compact(stats.peakExecutionsPerMinute) })
              : t('tiles.throughput.foot'),
          },
          {
            key: 'duration',
            label: t('tiles.duration.label'),
            scope: t('period.inline'),
            value: formatDuration(stats?.averageDuration),
            foot: t('tiles.duration.foot'),
          },
          {
            key: 'capacity',
            label: t('tiles.capacity.label'),
            scope: t('tiles.capacity.scope'),
            tone: utilisation >= 80 ? 'warn' : 'plain',
            value: percent(utilisation, 0),
            meter: utilisation,
            foot: <>
              {t('tiles.capacity.slots', { used: exact(stats?.workerCurrentJobs), total: exact(stats?.workerMaxCapacity) })}
              {' · '}
              {t('tiles.capacity.workers', { workers: exact(stats?.totalWorkers), instances: exact(stats?.totalWorkerInstances) })}
            </>,
            onClick: () => navigate('/workers'),
          },
          {
            key: 'total',
            label: t('tiles.total.label'),
            scope: t('tiles.total.scope'),
            value: compact(stats?.totalExecutions),
            title: exact(stats?.totalExecutions),
            foot: t('tiles.total.foot'),
            onClick: () => navigate('/executions'),
          },
        ]}
      />

      {/* The whole architecture at a glance, live. */}
      <SystemMap stats={stats} checks={checks} refresh={load} />
    </div>
  )
}

export default Dashboard
