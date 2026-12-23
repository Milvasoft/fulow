import PropTypes from 'prop-types'
import { Link } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import Icon from '../../components/Icon'
import Figures from '../../components/Figures'
import { formatNumber } from '../../i18n/format'
import { formatDurationMs } from '../../utils/dateUtils'
import { formatBytes } from '../Workers/workerHealth'
import { share } from './monitoringState'

const COMPONENTS = {
  PostgreSQL: { icon: 'database' },
  Redis: { icon: 'bolt' },
  RabbitMQ: { icon: 'swap_horiz' },
  Kafka: { icon: 'swap_horiz' },
  FileStore: { icon: 'folder', translated: true },
  Workers: { icon: 'dns', translated: true, to: '/workers' },
}

/** What Fulow stands on: a picture, a name and how fast it answers. Words appear only for what does not. */
export function ComponentStrip({ parts }) {
  const { t } = useTranslation('monitoring')

  return (
    <ul className="mvm-parts" aria-label={t('components.title')}>
      {parts.map(part => {
        const known = COMPONENTS[part.key] ?? { icon: 'build' }
        const state = t(`components.states.${part.state}`)
        const value = part.key === 'Workers'
          ? t('components.online', { online: formatNumber(part.online), total: formatNumber(part.total) })
          : part.state === 'good' ? formatDurationMs(part.ms) : state

        const body = (
          <>
            <span className="mvm-part-icon"><Icon name={known.icon} size={20} /></span>
            <span className="mvm-part-text">
              <strong>{known.translated ? t(`components.${part.key}`) : part.key}</strong>
              <span>{value}</span>
            </span>
            <span className="mvm-part-dot" role="img" aria-label={state} title={state} />
          </>
        )

        return (
          <li key={part.key} className={`mvm-part is-${part.state}`}>
            {known.to ? <Link to={known.to} className="mvm-part-body">{body}</Link> : <div className="mvm-part-body">{body}</div>}
          </li>
        )
      })}
    </ul>
  )
}

ComponentStrip.propTypes = { parts: PropTypes.array.isRequired }

/** What waits for a person. Not drawn at all when nothing does. */
export function Attention({ items }) {
  const { t } = useTranslation('monitoring')

  if (items.length === 0) return null

  return (
    <nav className="mvm-attention" aria-label={t('attention.title')} data-tour="monitoring.attention">
      {items.map(item => (
        <Link key={item.key} to={item.to} className={`mvm-chip is-${item.tone}`} title={item.detail || undefined}>
          <Icon name={item.icon} size={17} />
          <strong>{formatNumber(item.count)}</strong>
          <span>{t(`attention.${item.key}`, { count: item.count })}</span>
        </Link>
      ))}
    </nav>
  )
}

Attention.propTypes = { items: PropTypes.array.isRequired }

const percent = (value) => formatNumber(value, { maximumFractionDigits: 0 })
const level = (value) => (value >= 90 ? 'warn' : 'plain')

/** How much of the machine and of the database is used, and what AI and files took. */
export function Resources({ resources, activity }) {
  const { t } = useTranslation('monitoring')
  const machine = resources && !resources.collectionError ? resources : null
  const database = activity?.database
  const memory = machine ? share(machine.processMemoryMB, machine.totalMemoryMB) : 0
  const connections = database ? share(database.connections, database.maxConnections) : 0
  const cpu = machine?.recentCpuUsagePercent ?? machine?.cpuUsagePercent

  return (
    <Figures
      label={t('resources.title')}
      items={[
        machine && { key: 'cpu', label: t('resources.cpu'), value: percent(cpu), unit: '%', meter: cpu, tone: level(cpu), title: t('resources.cpuHint') },
        machine && { key: 'memory', label: t('resources.memory'), value: formatBytes(machine.processMemoryMB * 1048576), meter: memory, tone: level(memory), title: t('resources.memoryHint', { total: formatBytes(machine.totalMemoryMB * 1048576) }) },
        machine?.totalDiskGB > 0 && { key: 'disk', label: t('resources.disk'), value: percent(machine.diskUsagePercent), unit: '%', meter: machine.diskUsagePercent, tone: level(machine.diskUsagePercent), title: t('resources.diskHint', { free: formatBytes(machine.availableDiskGB * 1073741824) }) },
        database && { key: 'database', label: t('resources.database'), value: formatBytes(database.sizeBytes), meter: connections, tone: level(connections), title: t('resources.databaseHint', { used: formatNumber(database.connections), max: formatNumber(database.maxConnections) }) },
        activity?.files?.count > 0 && { key: 'files', label: t('resources.files'), value: formatBytes(activity.files.sizeBytes), title: t('resources.filesHint', { count: activity.files.count, value: formatNumber(activity.files.count) }) },
        activity?.ai?.calls > 0 && { key: 'ai', label: t('resources.ai'), value: formatNumber(activity.ai.cost, { style: 'currency', currency: 'USD', maximumFractionDigits: 2 }), title: t('resources.aiHint', { count: activity.ai.calls, value: formatNumber(activity.ai.calls), tokens: formatNumber(activity.ai.tokens) }) },
      ]}
    />
  )
}

Resources.propTypes = { resources: PropTypes.object, activity: PropTypes.object }
