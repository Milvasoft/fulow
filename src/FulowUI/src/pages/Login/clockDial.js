import { LEVELS, STILL, createGovernor, deviceFacts, drawsInSoftware, firstLevel, rememberLevel } from './dialQuality'

/**
 * The clock behind the login form: a day of 24 hours as rings of bars, midnight at the far side, clockwise. It shows
 * the real time, answers to the pointer and the keys, and opens into the panel after the sign-in.
 *
 * Plain WebGL 2 on one canvas, no library. Where that is missing the page simply has its dark ground.
 */

const RINGS = 25, FIRST_RING = 3.5, RING_GAP = 0.3
const GROUND = [0.0588, 0.149, 0.2157]
const IDLE_AFTER = 30_000, IDLE_GAP = 30

const BARS_VERTEX = `#version 300 es
precision highp float;
layout(location=0) in vec3 p; layout(location=1) in vec3 n; layout(location=2) in vec3 i;
uniform mat4 vp; uniform float t,sec,day,intro,open,dip,hold,slices; uniform vec3 mouse; uniform vec4 rip[8]; uniform int rips;
out float vh; out float vy; out vec3 vn; out float vr; out float past; out float hot;
const float TAU=6.2831853;
void main(){
  float a=i.x*TAU, r=i.y; vec2 rad=vec2(sin(a),-cos(a)), side=vec2(cos(a),sin(a)); vec2 c=rad*r;
  float swell=.5+.5*sin(c.x*.62+t*.42+sin(c.y*.5-t*.23)*1.5); swell*=.5+.5*sin(c.y*.55-t*.31+c.x*.21);
  float h=.05+swell*.62;
  float back=fract(sec-i.x);                                  // how long ago the second hand passed
  float sweep=exp(-back*26.)*smoothstep(0.,.006,back);
  h+=sweep*(.75+.55*sin(r*2.4+t*1.4));
  float job=i.z>.955&&r>5.2?pow(max(0.,sin(t*(.25+i.z*.4)+i.z*4000.)),22.):0.;
  h+=job*1.9;
  float m=exp(-dot(c-mouse.xy,c-mouse.xy)*.55)*mouse.z; h+=m*1.25;
  for(int k=0;k<rips;k++){ float d=length(c-rip[k].xy)-rip[k].z*8.; h+=exp(-d*d*2.2)*rip[k].w; }
  h+=hold*exp(-(r-3.5)*.2)*(.5+.5*sin(r*1.7-t*4.6))*1.05;     // waiting for the answer: calm rings roll outwards
  float o=smoothstep(0.,1.,open*2.2-(r-3.5)*.16);
  h=mix(h,1.15+.85*sin(r*1.15-t*1.7+a*3.),o);
  h*=1.-dip*.85;
  float g=clamp(intro*2.2-i.x*1.2,0.,1.); g=1.-pow(1.-g,4.); h=max(.02,h*g);
  vec2 q=c+side*p.x*(r*TAU/slices*mix(.6,.84,o))+rad*p.z*.215;
  vh=h; vy=p.y; vr=r; past=smoothstep(day+.0015,day-.0015,i.x);
  hot=clamp(sweep*.9+job+m*.45+o*.55,0.,1.);
  vn=vec3(side.x*n.x+rad.x*n.z,n.y,side.y*n.x+rad.y*n.z);
  gl_Position=vp*vec4(q.x,p.y*h,q.y,1.);
}`

const BARS_FRAGMENT = `#version 300 es
precision mediump float;
in float vh,vy,vr,past,hot; in vec3 vn; uniform highp vec4 veil; uniform float bare; out vec4 o;
void main(){
  vec3 bg=vec3(${GROUND}), low=vec3(.105,.255,.35), mid=vec3(.27,.41,.51), hi=vec3(.42,.64,.745), cream=vec3(.976,.953,.937);
  float k=clamp(vh/1.7,0.,1.);
  vec3 c=mix(low,mid,smoothstep(0.,.35,k)); c=mix(c,hi,smoothstep(.2,.8,k)*mix(.45,1.,past));
  c*=mix(.68,1.14,past);
  c=mix(c,cream,hot*(.35+.65*vy));
  vec3 N=normalize(vn); float l=N.y>.5?1.12:.42+.58*max(0.,dot(N,vec3(-.462,.821,.359)));
  c*=mix(vec3(.30,.44,.54),vec3(1.12),clamp((l-.42)/.7,0.,1.))*mix(.42,1.,smoothstep(0.,.9,vy*vh+.25*step(.5,N.y)));
  // Clear ground under the form and the logo.
  float f=max(smoothstep(7.6,10.9,vr),bare*smoothstep(veil.x,veil.y,gl_FragCoord.x));
  f=max(f,bare-bare*smoothstep(.55,1.25,length((gl_FragCoord.xy-vec2(0.,veil.w))/(veil.z*vec2(1.,.5)))));
  o=vec4(mix(c,bg,f),1.);
}`

const FACE_VERTEX = `#version 300 es
layout(location=0) in vec2 p; uniform mat4 vp; out vec2 uv;
void main(){ uv=p*.5+.5; gl_Position=vp*vec4(p.x*3.2,0.,p.y*3.2,1.); }`

const FACE_FRAGMENT = `#version 300 es
precision mediump float; in vec2 uv; uniform sampler2D tx; uniform float a; out vec4 o;
void main(){ o=texture(tx,uv)*a; }`

const two = x => String(x).padStart(2, '0')
const clamp = x => Math.min(1, Math.max(0, x))
const soft = x => x * x * x * (x * (x * 6 - 15) + 10)
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
const unit = a => { const l = Math.hypot(...a); return a.map(x => x / l) }

function program(gl, vertex, fragment) {
  const made = gl.createProgram()

  for (const [type, source] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]]) {
    const shader = gl.createShader(type)
    gl.shaderSource(shader, source)
    gl.compileShader(shader)
    gl.attachShader(made, shader)
  }

  gl.linkProgram(made)
  if (!gl.getProgramParameter(made, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(made) || 'The clock could not be drawn')

  const places = new Map()
  return { made, at: name => { if (!places.has(name)) places.set(name, gl.getUniformLocation(made, name)); return places.get(name) } }
}

/** A value that goes somewhere with a soft start and a soft landing, from wherever it is at that moment. */
function way() {
  let from = 0, to = 0, at = 0, ms = 1
  const now = () => from + (to - from) * soft(clamp((performance.now() - at) / ms))

  return { now, to(x, duration, delay = 0) { from = now(); to = x; ms = duration; at = performance.now() + delay } }
}

/** What the page gets when there is nothing to draw with: the same calls, no picture. */
const NOTHING = { ripple() {}, dip() {}, wait() {}, words() {}, stop() {}, enter: () => Promise.resolve() }

/**
 * Draws on `canvas` until `stop()`. `formEdge` returns the left edge of the form in pixels: the bars fade before it.
 */
export function createClockDial(canvas, { formEdge }) {
  const options = { antialias: true, alpha: false, powerPreference: 'low-power' }
  let software = false
  let gl = canvas.getContext?.('webgl2', { ...options, failIfMajorPerformanceCaveat: true })

  if (!gl) {
    software = true
    gl = canvas.getContext?.('webgl2', options)
  }

  if (!gl) return NOTHING

  const driver = gl.getExtension('WEBGL_debug_renderer_info')
  software ||= drawsInSoftware(gl.getParameter(driver ? driver.UNMASKED_RENDERER_WEBGL : gl.RENDERER))

  const calm = matchMedia('(prefers-reduced-motion: reduce)')
  let level = firstLevel(deviceFacts(software))
  const still = () => calm.matches || level === STILL
  const look = () => LEVELS[Math.min(level, LEVELS.length - 1)]

  let bars, face
  try {
    bars = program(gl, BARS_VERTEX, BARS_FRAGMENT)
    face = program(gl, FACE_VERTEX, FACE_FRAGMENT)
  } catch (error) {
    console.warn('Login clock:', error)
    return NOTHING
  }

  // ── Shapes ────────────────────────────────────────────────────────────────
  const fill = (target, data) => { const b = gl.createBuffer(); gl.bindBuffer(target, b); gl.bufferData(target, data, gl.STATIC_DRAW); return b }

  // A box without its bottom, which nobody sees.
  const corners = [], order = []
  for (const [n, a, b] of [[[0, 1, 0], [1, 0, 0], [0, 0, 1]], [[1, 0, 0], [0, 1, 0], [0, 0, 1]], [[-1, 0, 0], [0, 1, 0], [0, 0, 1]], [[0, 0, 1], [1, 0, 0], [0, 1, 0]], [[0, 0, -1], [1, 0, 0], [0, 1, 0]]]) {
    const first = corners.length / 6
    for (const [s, t] of [[-1, -1], [1, -1], [1, 1], [-1, 1]]) {
      const q = [0, 1, 2].map(j => (n[j] + a[j] * s + b[j] * t) / 2)
      corners.push(q[0], q[1] + 0.5, q[2], ...n)
    }
    order.push(first, first + 1, first + 2, first, first + 2, first + 3)
  }

  const barsShape = gl.createVertexArray()
  gl.bindVertexArray(barsShape)
  fill(gl.ARRAY_BUFFER, new Float32Array(corners))
  for (const k of [0, 1]) { gl.enableVertexAttribArray(k); gl.vertexAttribPointer(k, 3, gl.FLOAT, false, 24, k * 12) }
  fill(gl.ELEMENT_ARRAY_BUFFER, new Uint16Array(order))
  const places = gl.createBuffer()
  gl.bindBuffer(gl.ARRAY_BUFFER, places)
  gl.enableVertexAttribArray(2)
  gl.vertexAttribPointer(2, 3, gl.FLOAT, false, 0, 0)
  gl.vertexAttribDivisor(2, 1)

  let slices = 0
  const placeBars = () => {
    if (slices === look().slices) return
    slices = look().slices
    const data = new Float32Array(slices * RINGS * 3)
    for (let r = 0, e = 0; r < RINGS; r++) for (let s = 0; s < slices; s++) { data[e++] = (s + 0.5) / slices; data[e++] = FIRST_RING + r * RING_GAP; data[e++] = Math.random() }
    gl.bindBuffer(gl.ARRAY_BUFFER, places)
    gl.bufferData(gl.ARRAY_BUFFER, data, gl.STATIC_DRAW)
  }

  const faceShape = gl.createVertexArray()
  gl.bindVertexArray(faceShape)
  fill(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]))
  gl.enableVertexAttribArray(0)
  gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0)

  // ── The face: the time, then the greeting. It lies on the ground inside the rings. ────────────
  const paper = document.createElement('canvas'), pen = paper.getContext('2d'), texture = gl.createTexture()
  const sharp = gl.getExtension('EXT_texture_filter_anisotropic')
  let locale = 'en-US', hello = '', who = ''

  const drawFace = (date, greeting) => {
    const size = look().face
    if (paper.width !== size) paper.width = paper.height = size
    const family = getComputedStyle(document.documentElement).fontFamily
    const font = (weight, px) => `${weight} ${px}px ${family}`
    const fit = (text, weight, px, max) => { pen.font = font(weight, px); const w = pen.measureText(text).width; if (w > max) pen.font = font(weight, Math.floor(px * max / w)) }
    const time = Math.max(0, 1 - greeting * 1.8), welcome = clamp((greeting - 0.55) / 0.45), rise = (1 - time) * 34, drop = (1 - welcome) * 34

    pen.setTransform(size / 1024, 0, 0, size / 1024, 0, 0)
    pen.clearRect(0, 0, 1024, 1024)
    pen.textAlign = 'center'
    pen.textBaseline = 'middle'

    pen.globalAlpha = time
    pen.fillStyle = '#ffffff'
    pen.font = font(600, 268)
    pen.letterSpacing = '-10px'
    pen.fillText(`${two(date.getHours())}:${two(date.getMinutes())}`, 507, 500 - rise)
    pen.letterSpacing = '0px'
    pen.fillStyle = '#93cadf'
    pen.font = font(500, 74)
    pen.fillText(date.toLocaleDateString(locale, { day: 'numeric', month: 'long' }), 512, 680 - rise)
    pen.fillStyle = '#a9c0cd'
    pen.font = font(500, 50)
    for (const [hour, x, y] of [['00', 512, 62], ['06', 958, 512], ['12', 512, 966], ['18', 66, 512]]) pen.fillText(hour, x, y)

    pen.globalAlpha = welcome
    pen.fillStyle = '#ffffff'
    fit(hello, 600, 150, 860)
    pen.fillText(hello, 512, (who ? 462 : 512) + drop)
    pen.fillStyle = '#93cadf'
    fit(who, 500, 96, 760)
    pen.fillText(who, 512, 610 + drop)

    gl.bindTexture(gl.TEXTURE_2D, texture)
    gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true)
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, paper)
    gl.generateMipmap(gl.TEXTURE_2D)
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR)
    if (sharp) gl.texParameterf(gl.TEXTURE_2D, sharp.TEXTURE_MAX_ANISOTROPY_EXT, 8)
  }

  // ── Camera ────────────────────────────────────────────────────────────────
  let camera = null
  const matrix = new Float32Array(16)
  // `x` and `y` move the picture on the screen, so the clock can sit off centre without tilting.
  const lookFrom = (eye, ratio, x, y) => {
    const back = unit(eye), right = unit(cross([0, 1, 0], back)), up = cross(back, right), f = 1 / Math.tan(0.36), near = 1, far = 80
    const view = [right[0], up[0], back[0], 0, right[1], up[1], back[1], 0, right[2], up[2], back[2], 0, -dot(right, eye), -dot(up, eye), -dot(back, eye), 1]
    const lens = [f / ratio, 0, 0, 0, 0, f, 0, 0, -x, -y, (far + near) / (near - far), -1, 0, 0, 2 * far * near / (near - far), 0]
    for (let c = 0; c < 4; c++) for (let r = 0; r < 4; r++) { let sum = 0; for (let k = 0; k < 4; k++) sum += lens[k * 4 + r] * view[c * 4 + k]; matrix[c * 4 + r] = sum }
    camera = { eye, right, up, back, f, ratio, x, y }
  }

  /** The point of the ground under a point of the screen. */
  const ground = (px, py) => {
    const nx = (px / innerWidth * 2 - 1 - camera.x) * camera.ratio / camera.f, ny = (1 - py / innerHeight * 2 - camera.y) / camera.f
    const d = [0, 1, 2].map(i => camera.right[i] * nx + camera.up[i] * ny - camera.back[i])
    if (d[1] > -0.02) return null
    const k = -camera.eye[1] / d[1]
    return [camera.eye[0] + d[0] * k, camera.eye[2] + d[2] * k]
  }

  // ── What moves ────────────────────────────────────────────────────────────
  const ripples = [], ripData = new Float32Array(32)
  const mouse = { x: 0, y: 0, z: 0, tx: 0, ty: 0, tz: 0, cx: 0, cy: 0, px: 0, py: 0 }
  const open = way(), fall = way(), greet = way(), hold = way()
  const born = performance.now()
  let dipAt = -1e9, minute = -1, drawn = -1, last = 0, touched = born, timer = 0, request = 0, stopped = false, onFall = null

  const governor = createGovernor(steps => {
    if (onFall) return // not in the middle of the opening
    level = Math.min(STILL, level + steps)
    rememberLevel(level)
    minute = -1
  })

  function draw(now) {
    const quiet = still(), dt = Math.min(0.05, (now - last) / 1000)
    last = now
    placeBars()

    const pixels = Math.min(devicePixelRatio || 1, look().pixels), W = Math.round(innerWidth * pixels), H = Math.round(innerHeight * pixels)
    if (canvas.width !== W || canvas.height !== H) { canvas.width = W; canvas.height = H }

    const date = new Date(), greeting = greet.now(), opened = open.now(), k = fall.now()
    if (date.getMinutes() !== minute || greeting !== drawn) { minute = date.getMinutes(); drawn = greeting; drawFace(date, greeting) }

    const ease = 1 - Math.exp(-dt * 7)
    for (const [a, b] of [['x', 'tx'], ['y', 'ty'], ['z', 'tz'], ['cx', 'px'], ['cy', 'py']]) mouse[a] += (mouse[b] - mouse[a]) * ease

    const phone = innerWidth <= 860, ratio = W / H, life = (now - born) / 1000, intro = quiet ? 1 : clamp(life / 2.6)
    const mix = (a, b) => a + (b - a) * k, free = quiet ? 0 : 1 - k
    const turn = (-0.32 + mouse.cx * 0.1 * free + opened * 0.42) * (1 - k), up = mix(0.82 - mouse.cy * 0.05 * free + opened * 0.05, 1.545)
    const far = (phone ? 27 * Math.max(1, 0.5 / ratio) : 19.5 * Math.max(1, 1.5 / ratio)) - opened * 1.2 + (1 - intro) ** 3 * 6
    // At the end of the fall the open middle fills the screen.
    const distance = Math.exp(mix(Math.log(far), Math.log(2.7 / (0.376 * Math.hypot(1, ratio)))))
    lookFrom([Math.sin(turn) * Math.cos(up) * distance, Math.sin(up) * distance, Math.cos(turn) * Math.cos(up) * distance], ratio, (phone ? 0 : -0.34) * (1 - k), (phone ? 0.52 : -0.06) * (1 - k))

    gl.viewport(0, 0, W, H)
    gl.clearColor(...GROUND, 1)
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT)

    gl.enable(gl.DEPTH_TEST)
    gl.disable(gl.BLEND)
    gl.useProgram(bars.made)
    gl.bindVertexArray(barsShape)
    gl.uniformMatrix4fv(bars.at('vp'), false, matrix)
    const number = (name, x) => gl.uniform1f(bars.at(name), x)
    number('t', quiet ? 12 : life)
    number('sec', quiet ? 0.1 : (date.getSeconds() + date.getMilliseconds() / 1000) / 60)
    number('day', (date.getHours() * 60 + date.getMinutes()) / 1440)
    number('intro', intro)
    number('open', opened)
    number('dip', quiet ? 0 : Math.max(0, Math.sin(clamp((now - dipAt) / 620) * Math.PI)))
    number('hold', quiet ? 0 : hold.now())
    number('slices', slices)
    number('bare', 1 - opened)
    gl.uniform3f(bars.at('mouse'), mouse.x, mouse.y, quiet ? 0 : mouse.z)
    while (ripples.length && now - ripples[0].at > 2000) ripples.shift()
    ripples.forEach((r, i) => { const s = Math.max(0, (now - r.at) / 1000); ripData.set([r.x, r.y, s, r.power * (1 - s / 2) ** 2], i * 4) })
    gl.uniform1i(bars.at('rips'), quiet ? 0 : ripples.length)
    gl.uniform4fv(bars.at('rip'), ripData)
    const edge = phone ? 1e6 : formEdge() * pixels
    gl.uniform4f(bars.at('veil'), edge - 210 * pixels, edge - 24 * pixels, (phone ? 170 : 250) * pixels, H)
    gl.drawElementsInstanced(gl.TRIANGLES, order.length, gl.UNSIGNED_SHORT, 0, slices * RINGS)

    gl.enable(gl.BLEND)
    gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA)
    gl.useProgram(face.made)
    gl.bindVertexArray(faceShape)
    gl.uniformMatrix4fv(face.at('vp'), false, matrix)
    gl.uniform1f(face.at('a'), Math.min(1, intro * 1.6) * (1 - soft(clamp((k - 0.3) / 0.4))))
    gl.bindTexture(gl.TEXTURE_2D, texture)
    gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4)

    if (onFall) onFall(k)
  }

  // ── Pace ──────────────────────────────────────────────────────────────────
  function tick(now) {
    request = 0
    if (stopped || document.hidden) return

    // Nobody has moved for a while: half the frames, which nobody notices on slow bars.
    const gap = !onFall && now - touched > IDLE_AFTER ? Math.max(IDLE_GAP, look().gap) : look().gap
    const since = now - last

    if (since >= gap) {
      draw(now)
      if (!still()) governor.frame(since, gap)
    }

    if (still()) rest()
    else next()
  }

  const next = () => { if (!request && !stopped) request = requestAnimationFrame(tick) }

  // The still picture: once more when the minute changes.
  const rest = () => {
    clearTimeout(timer)
    timer = setTimeout(next, 60_100 - Date.now() % 60_000)
  }

  const wake = () => { if (document.hidden) return; governor.restart(); last = 0; next() }
  const overForm = target => !!target?.closest?.('[data-clock-form]')

  const onMove = event => {
    touched = performance.now()
    if (still() || event.pointerType === 'touch' || !camera) return
    mouse.px = event.clientX / innerWidth * 2 - 1
    mouse.py = event.clientY / innerHeight * 2 - 1
    const at = ground(event.clientX, event.clientY)
    mouse.tz = at && !overForm(event.target) ? 1 : 0
    if (at) { mouse.tx = at[0]; mouse.ty = at[1] }
  }
  const onLeave = () => { mouse.tz = 0 }
  const ripple = (x, y, power) => { touched = performance.now(); if (still()) return; ripples.push({ x, y, power, at: touched }); if (ripples.length > 8) ripples.shift() }
  const onDown = event => {
    if (!camera || overForm(event.target)) return
    const at = ground(event.clientX, event.clientY)
    if (at) ripple(at[0], at[1], 1.7)
  }
  const onLost = event => { event.preventDefault(); stop() }

  addEventListener('pointermove', onMove, { passive: true })
  addEventListener('pointerdown', onDown, { passive: true })
  addEventListener('resize', wake)
  calm.addEventListener('change', wake)
  document.addEventListener('visibilitychange', wake)
  document.documentElement.addEventListener('pointerleave', onLeave)
  canvas.addEventListener('webglcontextlost', onLost)
  document.fonts?.ready.then(() => { minute = -1; wake() })
  next()

  function stop() {
    if (stopped) return
    stopped = true
    cancelAnimationFrame(request)
    clearTimeout(timer)
    removeEventListener('pointermove', onMove)
    removeEventListener('pointerdown', onDown)
    removeEventListener('resize', wake)
    calm.removeEventListener('change', wake)
    document.removeEventListener('visibilitychange', wake)
    document.documentElement.removeEventListener('pointerleave', onLeave)
    canvas.removeEventListener('webglcontextlost', onLost)
    onFall?.(1)
    gl.getExtension('WEBGL_lose_context')?.loseContext()
  }

  return {
    stop,
    /** A ring from the middle, as big as `power`. */
    ripple: power => ripple(0, 0, power),
    /** The bars drop for a moment: something was not right. */
    dip: () => { dipAt = performance.now() },
    /** Rings roll outwards while the server is asked. */
    wait: on => hold.to(on ? 1 : 0, 700),
    /** The language of the date, and the greeting. */
    words: (code, greeting) => { locale = code; hello = greeting; minute = -1; next() },
    /**
     * Greets, lifts the bars and falls through the middle of the clock. Resolves when the screen is almost only
     * ground: the moment to show the next page behind it. At once where the picture stands still.
     */
    enter: name => new Promise(resolve => {
      if (stopped || still() || document.hidden) { resolve(); return }
      who = name
      onFall = k => { if (k > 0.62) resolve() }
      open.to(1, 1600)
      hold.to(0, 1400)
      greet.to(1, 850, 200)
      fall.to(1, 1700, 1050)
    }),
  }
}
