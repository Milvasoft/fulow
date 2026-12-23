/**
 * How much the clock on the login page draws. It starts from what the device says about itself and steps down when
 * the frames come too slowly, so an old laptop gets a lighter clock instead of a slow form.
 */
export const LEVELS = [
  { slices: 288, pixels: 1.75, gap: 11, face: 1024 },
  { slices: 288, pixels: 1.25, gap: 11, face: 1024 },
  { slices: 144, pixels: 1, gap: 11, face: 512 },
  { slices: 144, pixels: 0.75, gap: 30, face: 512 },
]

/** One picture of the clock, drawn again when the minute changes. */
export const STILL = LEVELS.length

const KEY = 'fulow-login-dial'

/** The level found on an earlier visit in this tab, else a guess from the device. */
export function firstLevel({ cores = 8, memory = 8, touch = false, software = false, saved = null } = {}) {
  if (software) return STILL
  if (saved !== null && saved !== '' && LEVELS[saved]) return Number(saved)
  if (Number(saved) === STILL && saved !== null && saved !== '') return STILL
  if (cores <= 2 || memory <= 2) return 2
  return cores <= 4 || memory <= 4 || touch ? 1 : 0
}

export function deviceFacts(software) {
  let saved = null

  try { saved = sessionStorage.getItem(KEY) } catch { /* the guess is enough */ }

  return { cores: navigator.hardwareConcurrency, memory: navigator.deviceMemory, touch: matchMedia('(pointer: coarse)').matches, software, saved }
}

export function rememberLevel(level) {
  try { sessionStorage.setItem(KEY, String(level)) } catch { /* measured again next time */ }
}

/** True for a driver that draws on the processor. */
export const drawsInSoftware = (renderer) => /swiftshader|llvmpipe|softpipe|software|basic render/i.test(renderer || '')

/**
 * Watches the time between drawn frames and says how many levels to step down. The median of a run is used, so one
 * long frame (another tab, a garbage collection) changes nothing. A run ends after a second at the latest: the slower
 * the device, the sooner it needs the answer.
 */
export function createGovernor(onSlow, { frames = 40, ms: longest = 1000, skip = 5 } = {}) {
  let times = [], sum = 0, seen = 0

  const restart = () => { times = []; sum = 0; seen = 0 }

  return {
    /** A pause or a new level: what was measured no longer counts. */
    restart,
    frame(ms, gap) {
      if (++seen <= skip) return
      times.push(ms)
      sum += ms
      if (times.length < frames && (sum < longest || times.length < 6)) return

      const median = times.sort((a, b) => a - b)[times.length >> 1]
      times = []
      sum = 0
      if (median > Math.max(26, gap * 1.6)) { restart(); onSlow(median > 60 ? 2 : 1) }
    },
  }
}
