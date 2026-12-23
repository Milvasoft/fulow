// The kind of work a worker or a job does, for its picture in the lists (KindTile). Read from the job types first,
// since a worker's id can be anything its owner likes; the id decides only when the types say nothing.

const KINDS = [
  { icon: 'bar_chart', tone: 'violet', match: /report/ },
  { icon: 'neurology', tone: 'violet', match: /^ai|aiprompt|\bai-/ },
  { icon: 'mail', tone: 'rose', match: /e-?mail/ },
  { icon: 'cleaning_services', tone: 'teal', match: /cleanup|retention|maintenance|archivejob/ },
  { icon: 'cloud', tone: 'blue', match: /^aws|^azure|^gcp|^databricks|^snowflake|cloud-?jobs/ },
  { icon: 'forum', tone: 'rose', match: /kafka|eventhub|servicebus|rabbit|messag/ },
  { icon: 'data_object', tone: 'teal', match: /mongo|redis|nosql|elastic|^search/ },
  { icon: 'database', tone: 'teal', match: /sql|schemasnapshot|dbt/ },
  { icon: 'deployed_code', tone: 'blue', match: /container|kubectl|rollout|docker|helm/ },
  { icon: 'terminal', tone: 'amber', match: /command|ssh/ },
  { icon: 'code_blocks', tone: 'amber', match: /script|notebook/ },
  { icon: 'cloud_upload', tone: 'blue', match: /storage|^s3|blob/ },
  { icon: 'folder_copy', tone: 'amber', match: /file|archive|s?ftp/ },
  { icon: 'public', tone: 'blue', match: /http|scrape/ },
]

const kindOf = (text) => KINDS.find(kind => kind.match.test(text.toLowerCase())) ?? null

/**
 * { icon, tone } for the job types (`names`) and the worker's id, or null when neither is telling.
 * With several types it is the kind at least half of them share, the earlier one on a tie.
 */
export function workKind(names, workerId) {
  const votes = new Map()
  for (const name of names ?? []) {
    const kind = name && kindOf(name)
    if (kind) votes.set(kind, (votes.get(kind) ?? 0) + 1)
  }

  let best = null
  for (const [kind, count] of votes) if (!best || count > votes.get(best)) best = kind

  if (best && votes.get(best) * 2 < names.length) best = null

  return best ?? (workerId ? kindOf(workerId) : null)
}
