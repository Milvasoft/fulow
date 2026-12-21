import { describe, expect, it } from 'vitest'
import { findSaveErrors, findWarnings, NODE_TYPE } from './workflowDoc'
import { unapprovedMcpTools } from '../agents'

const mcp = { kind: 'Mcp', name: 'crm', url: 'https://mcp.example.com', mcpTools: ['find_customer', 'refund'] }
const agentConfig = { connection: 'main', instructions: 'Answer the ticket.', tools: [mcp] }

const step = (tempId, nodeType, extra = {}) => ({ tempId, key: tempId, stepName: tempId, nodeType, inputText: '', config: null, ...extra })
const edge = (source, target) => ({ id: `${source}-${target}`, source, target })

const agent = step('reply', NODE_TYPE.agent, { config: agentConfig })
const send = step('send_mail', NODE_TYPE.task, { jobId: 'j', inputText: '{ "body": "{{ steps.reply.result.text }}" }' })
const approve = step('check', NODE_TYPE.approval, { config: { approvers: ['ops'] } })

const doc = (steps, edges) => ({ form: { name: 'x', scheduleInputText: '' }, steps, edges, schemaText: '' })

describe('unapprovedMcpTools', () => {
  it('is empty while every call waits, the default', () => {
    expect(unapprovedMcpTools(agentConfig)).toEqual([])
  })

  it('names the MCP tools left out of approveTools', () => {
    expect(unapprovedMcpTools({ ...agentConfig, approveTools: ['crm__refund'] })).toEqual(['crm__find_customer'])
    expect(unapprovedMcpTools({ ...agentConfig, approveTools: [] })).toEqual(['crm__find_customer', 'crm__refund'])
    expect(unapprovedMcpTools({ ...agentConfig, approveTools: ['*'] })).toEqual([])
  })
})

describe('findWarnings', () => {
  it('warns when an agent answer reaches a job with no approval in between', () => {
    const warnings = findWarnings({ steps: [agent, send], edges: [edge('reply', 'send_mail')] })

    expect(warnings).toHaveLength(1)
    expect(warnings[0]).toMatchObject({ stepId: 'send_mail', warning: true })
  })

  it('accepts the answer once every way there passes an approval', () => {
    expect(findWarnings({ steps: [agent, approve, send], edges: [edge('reply', 'check'), edge('check', 'send_mail')] })).toEqual([])
  })

  it('still warns when one way skips the approval', () => {
    const edges = [edge('reply', 'check'), edge('check', 'send_mail'), edge('reply', 'send_mail')]

    expect(findWarnings({ steps: [agent, approve, send], edges })).toHaveLength(1)
  })

  it('reads references in bracket form and ignores steps that do not use the answer', () => {
    const bracket = { ...send, inputText: '{ "body": "{{ steps[\'reply\'].result.text }}" }' }
    const other = { ...send, inputText: '{ "body": "{{ steps.replyCount.result }}" }' }

    expect(findWarnings({ steps: [agent, bracket], edges: [edge('reply', 'send_mail')] })).toHaveLength(1)
    expect(findWarnings({ steps: [agent, other], edges: [edge('reply', 'send_mail')] })).toEqual([])
  })

  it('warns about MCP tools that run without an approval', () => {
    const loose = { ...agent, config: { ...agentConfig, approveTools: [] } }

    expect(findWarnings({ steps: [loose], edges: [] }).map(w => w.stepId)).toEqual(['reply', 'reply'])
  })

  it('never stops a save', () => {
    const d = doc([agent, send], [edge('reply', 'send_mail')])

    expect(findSaveErrors(d).some(p => p.warning)).toBe(false)
    expect(findWarnings(d)).toHaveLength(1)
  })
})
