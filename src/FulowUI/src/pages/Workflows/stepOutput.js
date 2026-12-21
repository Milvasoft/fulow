// Finds what of a step's output reads best as a table: a list of rows, such as a query result or a parsed file.

export const MAX_TABLE_ROWS = 200
export const MAX_TABLE_COLUMNS = 30
const MAX_DEPTH = 3

const isRow = (value) => value !== null && typeof value === 'object' && !Array.isArray(value)

/** Parses an output that may be JSON text. */
export function parseOutput(output) {
  if (typeof output !== 'string') return output

  try {
    return JSON.parse(output)
  } catch {
    return output
  }
}

/**
 * The lists of rows in a value, largest first, as `{ path, rows }`. A list counts when most of its items are objects;
 * the path is dotted from the output (empty for the output itself).
 */
export function findTables(value) {
  const found = []

  const walk = (node, path, depth) => {
    if (Array.isArray(node)) {
      const objects = node.filter(isRow).length
      if (node.length > 0 && objects / node.length >= 0.8) found.push({ path, rows: node })
      return
    }

    if (!isRow(node) || depth >= MAX_DEPTH) return

    for (const [key, child] of Object.entries(node)) walk(child, path ? `${path}.${key}` : key, depth + 1)
  }

  walk(value, '', 0)

  return found.sort((a, b) => b.rows.length - a.rows.length)
}

/** The columns of rows: the keys of the first rows, in the order they first appear. */
export function columnsOf(rows) {
  const columns = []
  const seen = new Set()

  for (const row of rows.slice(0, 50)) {
    if (!isRow(row)) continue

    for (const key of Object.keys(row)) {
      if (!seen.has(key)) {
        seen.add(key)
        columns.push(key)
      }
    }
  }

  return columns.slice(0, MAX_TABLE_COLUMNS)
}

/** A cell as text: objects and lists as JSON, nothing as an empty text. */
export function cellText(value) {
  if (value === null || value === undefined) return ''
  if (typeof value === 'object') return JSON.stringify(value)

  return String(value)
}

/** Rows as CSV (RFC 4180): every cell quoted when it needs to be. */
export function toCsv(rows, columns = columnsOf(rows)) {
  const quote = (text) => (/[",\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text)
  const lines = [columns.map(quote).join(',')]

  for (const row of rows) lines.push(columns.map(c => quote(cellText(isRow(row) ? row[c] : undefined))).join(','))

  return lines.join('\r\n')
}

/** Whether an output is the report of a data quality step. */
export const isQualityReport = (value) => isRow(value) && typeof value.passed === 'boolean' && Array.isArray(value.checks)
