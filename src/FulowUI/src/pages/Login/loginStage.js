/** How far the sign-in has come. The scene joins one shape more to the flow at each step. */
export const STAGES = ['idle', 'user', 'secret', 'running']

/**
 * @param {{ username?: string, password?: string, loading?: boolean, codeNeeded?: boolean, autofilled?: boolean }} form
 * `autofilled`: the browser filled the fields but tells the page their values only after the first click.
 */
export function loginStage({ username = '', password = '', loading = false, codeNeeded = false, autofilled = false }) {
  if (loading) return 'running'
  if (codeNeeded || autofilled) return 'secret'
  if (!username.trim()) return 'idle'

  return password ? 'secret' : 'user'
}
