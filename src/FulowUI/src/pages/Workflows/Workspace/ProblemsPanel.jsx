import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import Icon from '../../../components/Icon'
import { SHOW_PROBLEM_EVENT } from '../WorkflowBuilder/nodeDrag'

/**
 * The dock's "problems" tab: everything that would stop the canvas from being published, as it is
 * edited. A problem in a step selects that step on the canvas; one in the settings opens them.
 * Warnings (`warning: true`) come last and stop nothing: they point at AI agents whose answers or
 * tools reach other steps with no person in between.
 */
function ProblemsPanel({ problems }) {
  const { t } = useTranslation('workflows')

  if (problems.length === 0) {
    return (
      <div className="wsx-problems-ok">
        <Icon name="check_circle" size={18} /> {t('workspace.dock.problemsNone')}
      </div>
    )
  }

  const show = (problem) => window.dispatchEvent(new CustomEvent(SHOW_PROBLEM_EVENT, { detail: { stepId: problem.stepId, inSettings: problem.inSettings } }))

  return (
    <div className="wsx-problems">
      <p className="wsx-dock-note">{t(problems.every(p => p.warning) ? 'workspace.dock.warningsNote' : 'workspace.dock.problemsNote')}</p>
      {problems.map((problem, index) => (
        <button
          key={`${problem.stepId ?? 'wf'}:${index}`}
          type="button"
          className={'wsx-problem' + (problem.warning ? ' wsx-problem--warning' : '')}
          onClick={() => show(problem)}
          disabled={!problem.stepId && !problem.inSettings}
        >
          <Icon name={problem.warning ? 'shield' : 'warning'} size={16} />
          <span>{problem.message}</span>
          {(problem.stepId || problem.inSettings) && <Icon name="arrow_forward" size={14} className="wsx-problem-go" />}
        </button>
      ))}
    </div>
  )
}

ProblemsPanel.propTypes = {
  problems: PropTypes.arrayOf(PropTypes.shape({
    message: PropTypes.string.isRequired,
    stepId: PropTypes.string,
    inSettings: PropTypes.bool,
    warning: PropTypes.bool,
  })).isRequired,
}

export default ProblemsPanel
