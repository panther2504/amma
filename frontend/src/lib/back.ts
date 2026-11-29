/**
 * One shared stack for the phone's back button: the most recently opened thing (a popup sheet, then a page)
 * closes first. Each opened layer adds a browser-history entry, so Android's back button pops it.
 */
type Handler = { id: number; fn: () => void }
const stack: Handler[] = []
let seq = 0
let ignore = 0
const queued: number[] = []
let installed = false

function install() {
  if (installed) return
  installed = true
  addEventListener('popstate', () => {
    if (ignore > 0) {
      ignore--
      // History entries for layers opened while we were stepping back.
      while (ignore === 0 && queued.length) history.pushState({ ammaBack: queued.shift() }, '')
      return
    }
    stack.pop()?.fn()
  })
}

/** Registers a layer that the back button should close. Returns its id. */
export function pushBack(fn: () => void): number {
  install()
  const id = ++seq
  stack.push({ id, fn })
  if (ignore > 0) queued.push(id)
  else history.pushState({ ammaBack: id }, '')
  return id
}

/** Closes a layer from code (button, backdrop, swipe): runs it now and removes its history entry. */
export function closeBack(id: number) {
  const i = stack.findIndex(h => h.id === id)
  if (i < 0) return
  const [h] = stack.splice(i, 1)
  const q = queued.indexOf(id)
  if (q >= 0) queued.splice(q, 1)
  else { ignore++; history.back() }
  h.fn()
}
