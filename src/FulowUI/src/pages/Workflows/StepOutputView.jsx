import { useMemo, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import Icon from '../../components/Icon'
import JsonView from '../../components/JsonView'
import { Segmented } from '../../components/JobDataForm/fields'
import QualityReport from './WorkflowBuilder/QualityReport'
import { MAX_TABLE_ROWS, cellText, columnsOf, findTables, isQualityReport, parseOutput, toCsv } from './stepOutput'
import '../../components/JobDataForm/JobDataForm.css'

/**
 * A step's output: as a table when it holds a list of rows (a query result, a parsed file), with a CSV download, or as
 * JSON. The report of a data quality step is shown above it.
 */
function StepOutputView({ output, name = 'output', fileName = 'output' }) {
  const { t } = useTranslation('workflowView')
  const value = useMemo(() => parseOutput(output), [output])
  const tables = useMemo(() => findTables(value), [value])
  const [view, setView] = useState(tables.length > 0 ? 'table' : 'json')
  const [tableIndex, setTableIndex] = useState(0)

  const table = tables[Math.min(tableIndex, tables.length - 1)]
  const columns = useMemo(() => (table ? columnsOf(table.rows) : []), [table])

  const download = () => {
    const blob = new Blob([toCsv(table.rows, columns)], { type: 'text/csv;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = `${fileName}${table.path ? `-${table.path.replace(/\./g, '-')}` : ''}.csv`
    link.click()
    URL.revokeObjectURL(url)
  }

  return (
    <div className="wfr-output">
      {isQualityReport(value) && <QualityReport report={value} />}

      {tables.length > 0 && (
        <div className="wfr-output-bar">
          <Segmented
            size="sm"
            value={view}
            onChange={setView}
            ariaLabel={t('run.outputView.label')}
            options={[{ value: 'table', label: t('run.outputView.table'), icon: 'table_rows' }, { value: 'json', label: 'JSON', icon: 'data_object' }]}
          />
          {view === 'table' && tables.length > 1 && (
            <Segmented
              size="sm"
              value={tableIndex}
              onChange={setTableIndex}
              ariaLabel={t('run.outputView.list')}
              options={tables.slice(0, 4).map((x, i) => ({ value: i, label: x.path || name }))}
            />
          )}
          {view === 'table' && (
            <button type="button" className="dtl-btn dtl-btn--secondary dtl-btn--sm" data-tour="runs.output-csv" onClick={download}>
              <Icon name="download" size={14} /> CSV
            </button>
          )}
        </div>
      )}

      {view === 'table' && table ? (
        <>
          <div className="wfr-output-table" role="region" aria-label={t('run.outputView.table')} tabIndex={0}>
            <table>
              <thead>
                <tr>
                  <th className="is-index">#</th>
                  {columns.map(c => <th key={c}>{c}</th>)}
                </tr>
              </thead>
              <tbody>
                {table.rows.slice(0, MAX_TABLE_ROWS).map((row, i) => (
                  // Rows have no id of their own; their place is their identity here.
                  // eslint-disable-next-line react/no-array-index-key
                  <tr key={i}>
                    <td className="is-index">{i + 1}</td>
                    {columns.map(c => {
                      const text = cellText(row?.[c])
                      return <td key={c} title={text.length > 60 ? text : undefined} className={row?.[c] == null ? 'is-null' : undefined}>{row?.[c] == null ? '∅' : text}</td>
                    })}
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          <span className="wfr-output-note">
            {table.rows.length > MAX_TABLE_ROWS
              ? t('run.outputView.someRows', { shown: MAX_TABLE_ROWS, count: table.rows.length })
              : t('run.outputView.rows', { count: table.rows.length })}
          </span>
        </>
      ) : (
        <JsonView data={output} name={name} maxHeight={360} collapsible />
      )}
    </div>
  )
}

StepOutputView.propTypes = {
  output: PropTypes.any,
  name: PropTypes.string,
  fileName: PropTypes.string,
}

export default StepOutputView
