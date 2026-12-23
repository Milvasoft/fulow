import { describe, expect, it } from 'vitest'
import { attentionItems, componentStates, queueHealth, systemHealth, toMs, verdict } from './monitoringState'

const queue = (healthStatus, x = {}) => ({ queueName: 'q', healthStatus, messageCount: 0, consumerCount: 1, ...x })
const healthy = { overallHealth: 'Healthy', dispatcherEnabled: true, queueStats: [queue('Healthy')] }
const up = componentStates([{ name: 'PostgreSQL', status: 'Healthy', duration: '00:00:00.0120000' }], { online: 2, total: 2 })

describe('monitoringState', () => {
  it('reads 3 as degraded for the system and as unreachable for a queue', () => {
    expect(systemHealth(3)).toBe('Degraded')
    expect(queueHealth(3)).toBe('Unavailable')
    expect(queueHealth(undefined)).toBe('Unknown')
  })

  it('reads durations of .NET', () => {
    expect(toMs('00:00:01.5000000')).toBe(1500)
    expect(toMs(12)).toBe(12)
    expect(toMs('x')).toBeNull()
  })

  it('is well when everything is', () => {
    expect(verdict({ health: healthy, components: up })).toEqual({ severity: 'success', reason: null })
  })

  it('says nothing before the first answer', () => {
    expect(verdict({ health: null }).severity).toBe('idle')
  })

  it('puts a part that is down before everything else', () => {
    const components = componentStates([{ name: 'Redis', status: 'Unhealthy' }])
    const health = { ...healthy, dispatcherEnabled: false, queueStats: [queue('Critical')] }

    expect(verdict({ health, components })).toMatchObject({ severity: 'danger', reason: 'componentDown', name: 'Redis' })
  })

  it('is critical when no queue can be read, not when one is missing', () => {
    expect(verdict({ health: { ...healthy, queueStats: [queue('Unavailable')] } })).toMatchObject({ severity: 'danger', reason: 'queuesUnreachable' })
    expect(verdict({ health: { ...healthy, queueStats: [queue('Healthy'), queue('Unavailable')] } }).severity).toBe('success')
  })

  it('says the stopped dispatcher before the queues it fills, with their severity', () => {
    const health = { ...healthy, dispatcherEnabled: false, queueStats: [queue('Critical')] }

    expect(verdict({ health })).toMatchObject({ severity: 'danger', reason: 'dispatcherStopped' })
  })

  it('warns about a long wait, a full disk and few free connections', () => {
    const now = Date.parse('2026-01-01T12:00:00Z')
    const waiting = (at) => ({ executions: { oldestQueuedAt: at } })

    expect(verdict({ health: healthy, now, activity: waiting('2026-01-01T11:40:00Z') }).reason).toBe('longWait')
    expect(verdict({ health: healthy, now, activity: waiting('2026-01-01T11:55:00Z') }).severity).toBe('success')
    expect(verdict({ health: healthy, resources: { totalDiskGB: 100, diskUsagePercent: 95 } }).reason).toBe('diskNearlyFull')
    expect(verdict({ health: healthy, activity: { database: { connections: 95, maxConnections: 100 } } }).reason).toBe('connectionsNearlyFull')
  })

  it('warns about a queue nobody reads, except in PostgreSQL where workers never attach', () => {
    const at = (transport) => verdict({ health: { ...healthy, queueStats: [queue('Healthy', { transport, messageCount: 3, consumerCount: 0 })] } })

    expect(at('RabbitMQ')).toMatchObject({ severity: 'warning', reason: 'queuesStarved', count: 1 })
    expect(at('Postgres').severity).toBe('success')
  })

  it('tells no worker from some workers and from none registered', () => {
    const state = (online, total) => componentStates([], { online, total })[0].state

    expect(state(0, 3)).toBe('bad')
    expect(state(2, 3)).toBe('warn')
    expect(state(0, 0)).toBe('good')
  })

  it('lists only what is there and leads a single failing trigger to its workflow', () => {
    const items = attentionItems({ executions: { unresolvedFailures: 0, held: 2 }, triggers: { failing: 1, failingTriggers: [{ workflowId: 'w1', name: 'Mail' }] } })

    expect(items.map(i => i.key)).toEqual(['triggers', 'held'])
    expect(items[0]).toMatchObject({ to: '/workflows/w1', detail: 'Mail' })
    expect(attentionItems(null)).toEqual([])
  })
})
