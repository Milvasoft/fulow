import { describe, expect, it } from 'vitest'
import { cellText, columnsOf, findTables, isQualityReport, parseOutput, toCsv } from './stepOutput'

describe('stepOutput', () => {
  it('parses JSON text and keeps other text', () => {
    expect(parseOutput('{"a":1}')).toEqual({ a: 1 })
    expect(parseOutput('plain')).toBe('plain')
    expect(parseOutput({ a: 1 })).toEqual({ a: 1 })
  })

  it('finds lists of rows, largest first', () => {
    const output = { rowCount: 3, rows: [{ id: 1 }, { id: 2 }, { id: 3 }], meta: { errors: [{ code: 'x' }] }, tags: ['a', 'b'] }
    const tables = findTables(output)

    expect(tables.map(t => t.path)).toEqual(['rows', 'meta.errors'])
    expect(findTables([{ a: 1 }])[0].path).toBe('')
    expect(findTables({ a: 1 })).toEqual([])
  })

  it('takes columns in the order they appear', () => {
    expect(columnsOf([{ a: 1, b: 2 }, { c: 3, a: 4 }])).toEqual(['a', 'b', 'c'])
  })

  it('writes cells and CSV', () => {
    expect(cellText(null)).toBe('')
    expect(cellText({ x: 1 })).toBe('{"x":1}')
    expect(toCsv([{ a: 'x,y', b: 'say "hi"' }, { a: 1 }])).toBe('a,b\r\n"x,y","say ""hi"""\r\n1,')
  })

  it('tells a quality report', () => {
    expect(isQualityReport({ passed: true, checks: [] })).toBe(true)
    expect(isQualityReport({ passed: 'yes', checks: [] })).toBe(false)
  })
})
