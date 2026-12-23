import PropTypes from 'prop-types'
import Icon from './Icon'
import { workKind } from '../utils/workKind'
import './KindTile.css'

/**
 * What a worker or a job does, as a picture: an envelope for mail, a cylinder for SQL. It lets a list be scanned
 * without reading names. `mark` is the small state in the corner: 'good', 'warn', 'bad' or 'paused'.
 */
function KindTile({ names, workerId, fallback, mark, label }) {
  const kind = workKind(names, workerId)

  return (
    <span className={`kind-tile is-${kind?.tone ?? 'slate'}`} title={label}>
      <Icon name={kind?.icon ?? fallback} size={20} />
      {mark && (
        <span className={`kind-tile-mark is-${mark}`} role="img" aria-label={label}>
          {mark === 'paused' && <Icon name="pause" size={10} filled />}
        </span>
      )}
    </span>
  )
}

KindTile.propTypes = {
  names: PropTypes.arrayOf(PropTypes.string),
  workerId: PropTypes.string,
  fallback: PropTypes.string.isRequired,
  mark: PropTypes.oneOf(['good', 'warn', 'bad', 'paused']),
  label: PropTypes.string,
}

export default KindTile
