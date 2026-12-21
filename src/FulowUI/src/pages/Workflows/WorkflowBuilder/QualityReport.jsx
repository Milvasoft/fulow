import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import Icon from '../../../components/Icon'

/**
 * The report of a data quality step: whether it passes, and every check with how many rows fail it and a few of them.
 * Used by the Transform editor's test and the run page.
 */
function QualityReport({ report, durationMs }) {
  const { t } = useTranslation('transform')

  if (!report || !Array.isArray(report.checks)) return null

  const passed = report.passed === true

  return (
    <div className={`wfb-quality-report ${passed ? 'is-passed' : 'is-failed'}`} role="status" data-tour-state={passed ? 'quality-passed' : 'quality-failed'}>
      <div className="wfb-quality-head">
        <Icon name={passed ? 'verified' : 'report'} size={16} />
        <strong>{passed ? t('quality.report.passed') : t('quality.report.failed', { count: report.failed })}</strong>
        <span className="wfb-quality-meta">
          {t('quality.report.rows', { count: report.rows ?? 0 })}
          {report.warnings > 0 && ` · ${t('quality.report.warnings', { count: report.warnings })}`}
          {durationMs != null && ` · ${Math.round(durationMs)} ms`}
        </span>
      </div>
      <ul className="wfb-quality-checks">
        {report.checks.map(check => (
          <li key={check.name} className={check.passed ? 'is-passed' : check.severity === 'warn' ? 'is-warn' : 'is-failed'}>
            <Icon name={check.passed ? 'check_circle' : check.severity === 'warn' ? 'warning' : 'cancel'} size={14} />
            <span className="wfb-quality-name">{check.name}</span>
            <span className="wfb-quality-message">{check.message}</span>
            {!check.passed && check.samples?.length > 0 && (
              <code className="wfb-quality-samples">
                {check.samples.map(s => `#${s.row + 1}: ${s.value === undefined || s.value === null ? '∅' : JSON.stringify(s.value)}`).join('  ')}
              </code>
            )}
          </li>
        ))}
      </ul>
    </div>
  )
}

QualityReport.propTypes = {
  report: PropTypes.shape({
    passed: PropTypes.bool,
    rows: PropTypes.number,
    failed: PropTypes.number,
    warnings: PropTypes.number,
    checks: PropTypes.arrayOf(PropTypes.object),
  }),
  durationMs: PropTypes.number,
}

export default QualityReport
