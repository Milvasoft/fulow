import { describe, expect, it } from 'vitest'
import { workKind } from './workKind'

describe('workKind', () => {
  it('reads the job type', () => {
    expect(workKind(['SendEmailJob']).icon).toBe('mail')
    expect(workKind(['SqlExecutionJob', 'SchemaSnapshotJob']).icon).toBe('database')
    expect(workKind(['WorkflowDurationTrendReportJob']).icon).toBe('bar_chart')
    expect(workKind(['MongoJob', 'RedisJob', 'SearchJob']).icon).toBe('data_object')
  })

  it('takes the kind most types share', () => {
    expect(workKind(['ArchiveCompressJob', 'HttpRequestSenderJob', 'FileCopyJob']).icon).toBe('folder_copy')
  })

  it('does not name a worker after one odd type', () => {
    expect(workKind(['AlwaysFailingJob', 'FileDemoJob', 'HaveResultJob'], 'sample-worker')).toBeNull()
  })

  it('asks the worker id only when the types say nothing', () => {
    expect(workKind(['PostPublishJob'], 'email-worker').icon).toBe('mail')
    expect(workKind(['SendEmailJob'], 'http-worker').icon).toBe('mail')
  })

  it('is null when nothing is telling', () => {
    expect(workKind(['PostPublishJob'], 'sousial')).toBeNull()
    expect(workKind(undefined, undefined)).toBeNull()
  })
})
