import { useEffect, useId, useRef, useState } from 'react'
import PropTypes from 'prop-types'
import { STAGES } from './loginStage'
import './LoginScene.css'

/*
 * The shapes of the Fulow logo as a flow that the sign-in completes: each filled field joins one more shape, signing in
 * joins the rest. Shapes, necks and drops share one "goo" filter (blur, then a hard alpha edge), which makes them melt
 * into each other where they come close.
 */
const LAYOUTS = {
  tall: {
    width: 360, height: 460, neck: 42, drop: 14, pulse: 7, cursor: 24, blur: 9, icon: 42,
    points: [[90, 72], [272, 118], [98, 226], [276, 304], [116, 390]],
    sizes: [112, 118, 98, 106, 110],
  },
  wide: {
    width: 400, height: 120, neck: 18, drop: 6, pulse: 3.5, cursor: 11, blur: 4, icon: 24,
    points: [[42, 74], [122, 44], [202, 76], [282, 44], [360, 74]],
    sizes: [54, 56, 47, 52, 54],
  },
}

const NODES = [
  { icon: 'person', shape: 'square', from: 'user' },
  { icon: 'key', shape: 'circle', from: 'secret' },
  { icon: 'shield', shape: 'diamond', from: 'running' },
  { icon: 'account_tree', shape: 'squircle', from: 'running' },
  { icon: 'check', shape: 'circle', from: 'running', last: true },
]

const NARROW = '(max-width: 620px)'
const STILL = '(prefers-reduced-motion: reduce)'

function useMedia(query) {
  const [matches, setMatches] = useState(() => window.matchMedia?.(query).matches ?? false)

  useEffect(() => {
    const media = window.matchMedia?.(query)
    if (!media) return undefined
    const update = () => setMatches(media.matches)
    update()
    media.addEventListener('change', update)
    return () => media.removeEventListener('change', update)
  }, [query])

  return matches
}

function Shape({ shape, x, y, size }) {
  if (shape === 'circle') return <circle cx={x} cy={y} r={size / 2} />

  const radius = { square: 0.12, diamond: 0.16, squircle: 0.36 }[shape] * size

  return (
    <rect
      x={x - size / 2} y={y - size / 2} width={size} height={size} rx={radius}
      transform={shape === 'diamond' ? `rotate(45 ${x} ${y})` : undefined}
    />
  )
}

Shape.propTypes = { shape: PropTypes.string, x: PropTypes.number, y: PropTypes.number, size: PropTypes.number }

/** The panel's picture. Decoration only: the form says everything it shows. */
function LoginScene({ stage, failed }) {
  const goo = `goo-${useId().replace(/:/g, '')}`
  const root = useRef(null)
  const cursor = useRef(null)
  const layout = LAYOUTS[useMedia(NARROW) ? 'wide' : 'tall']
  const still = useMedia(STILL)
  const { points, sizes, width, height } = layout
  const reached = STAGES.indexOf(stage)
  const path = `M${points.map(p => p.join(' ')).join('L')}`

  // A drop follows the pointer and melts into the shapes; the shapes lean towards it. Written to the elements directly:
  // this runs on every frame, and stops by itself once the drop has caught up.
  useEffect(() => {
    const svg = root.current
    const panel = svg?.parentElement
    if (!panel || still) return undefined

    const at = { x: width / 2, y: height / 2, s: 0 }
    const to = { ...at }
    let frame = 0

    const step = () => {
      for (const key of ['x', 'y', 's']) at[key] += (to[key] - at[key]) * 0.16
      cursor.current?.setAttribute('transform', `translate(${at.x.toFixed(1)} ${at.y.toFixed(1)}) scale(${at.s.toFixed(3)})`)
      svg.style.setProperty('--lean-x', ((at.x / width - 0.5) * at.s).toFixed(3))
      svg.style.setProperty('--lean-y', ((at.y / height - 0.5) * at.s).toFixed(3))
      const resting = Math.abs(to.x - at.x) + Math.abs(to.y - at.y) < 0.2 && Math.abs(to.s - at.s) < 0.005
      frame = resting ? 0 : requestAnimationFrame(step)
    }
    const run = () => { frame ||= requestAnimationFrame(step) }

    const move = (event) => {
      if (event.pointerType === 'touch') return
      const matrix = svg.getScreenCTM()
      if (!matrix) return
      const point = new DOMPoint(event.clientX, event.clientY).matrixTransform(matrix.inverse())
      // The drop appears under the pointer instead of flying in from where it was last.
      if (at.s < 0.02) Object.assign(at, { x: point.x, y: point.y })
      Object.assign(to, { x: point.x, y: point.y, s: 1 })
      run()
    }
    const leave = () => { to.s = 0; run() }

    panel.addEventListener('pointermove', move)
    panel.addEventListener('pointerleave', leave)
    return () => {
      cancelAnimationFrame(frame)
      panel.removeEventListener('pointermove', move)
      panel.removeEventListener('pointerleave', leave)
    }
  }, [width, height, still])

  const nodes = (content) => NODES.map((node, i) => {
    const [x, y] = points[i]
    const on = STAGES.indexOf(node.from) <= reached

    return (
      <g key={node.icon} className={`scene-node scene-node-${i + 1} ${on ? 'on' : ''} ${node.last ? 'last' : ''}`}>
        <g className="scene-float"><g className="scene-size">{content(node, x, y, i)}</g></g>
      </g>
    )
  })

  return (
    <svg
      ref={root}
      className={`login-scene ${failed ? 'failed' : ''}`}
      data-stage={stage}
      viewBox={`0 0 ${width} ${height}`}
      aria-hidden="true"
      focusable="false"
    >
      <defs>
        <filter id={goo} x="0" y="0" width={width} height={height} filterUnits="userSpaceOnUse" colorInterpolationFilters="sRGB">
          <feGaussianBlur stdDeviation={layout.blur} />
          <feColorMatrix values="1 0 0 0 0  0 1 0 0 0  0 0 1 0 0  0 0 0 24 -10" />
        </filter>
      </defs>

      <path className="scene-track" d={path} />

      <g filter={`url(#${goo})`}>
        {points.slice(1).map(([x, y], i) => (
          <line
            key={i}
            className={`scene-neck scene-neck-${i + 1} ${reached > (i < 2 ? i : 2) ? 'on' : ''}`}
            x1={points[i][0]} y1={points[i][1]} x2={x} y2={y}
            strokeWidth={layout.neck} pathLength="1"
          />
        ))}
        {[0, 1].map(i => (
          <circle key={i} className={`scene-drop scene-drop-${i + 1}`} r={layout.drop} style={{ offsetPath: `path("${path}")` }} />
        ))}
        {nodes((node, x, y, i) => <Shape shape={node.shape} x={x} y={y} size={sizes[i]} />)}
        <g ref={cursor} transform="scale(0)"><circle className="scene-cursor" r={layout.cursor} /></g>
      </g>

      <circle className="scene-pulse" r={layout.pulse} style={{ offsetPath: `path("${path}")` }} />

      {nodes((node, x, y) => (
        <text className="scene-icon material-symbols-outlined" x={x} y={y} style={{ fontSize: layout.icon }}>
          {node.last && failed ? 'close' : node.icon}
        </text>
      ))}
    </svg>
  )
}

LoginScene.propTypes = {
  stage: PropTypes.oneOf(STAGES).isRequired,
  failed: PropTypes.bool,
}

export default LoginScene
