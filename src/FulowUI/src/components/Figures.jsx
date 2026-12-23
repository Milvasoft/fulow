import PropTypes from 'prop-types'
import './Figures.css'

/**
 * The figures of a page, in one panel: a label, a value with its unit, and a line that says what the value rests on.
 * One panel instead of a row of cards, so they read as one statement and leave the cards to the content.
 *
 * A figure with `onClick` is a button that leads to the list behind it. `scope` is the period or the set a figure
 * covers, when it is not the one of the page.
 */
function Figures({ items, className = '', label }) {
  const shown = items.filter(Boolean)

  return (
    <div className={`fig ${className}`} role="group" aria-label={label}>
      {shown.map(item => {
        const Element = item.onClick ? 'button' : 'div'

        return (
          <Element
            key={item.key}
            type={item.onClick ? 'button' : undefined}
            className={`fig-item is-${item.tone ?? 'plain'}`}
            onClick={item.onClick}
            data-tour={item.tour}
          >
            <span className="fig-label">{item.label}{item.scope && <span className="fig-scope">{item.scope}</span>}</span>
            <span className="fig-value" title={item.title}>{item.value}{item.unit && <span className="fig-unit">{item.unit}</span>}</span>
            {item.meter != null && (
              <span className="fig-meter" aria-hidden="true">
                <span style={{ width: item.meter > 0 ? `${Math.max(1.5, Math.min(100, item.meter))}%` : 0 }} />
              </span>
            )}
            {item.foot && <span className="fig-foot">{item.foot}</span>}
          </Element>
        )
      })}
    </div>
  )
}

Figures.propTypes = {
  items: PropTypes.array.isRequired,
  className: PropTypes.string,
  label: PropTypes.string,
}

export default Figures
