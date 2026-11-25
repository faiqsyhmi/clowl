import { atom, read, update } from 'claude-code'
import type { Register, ThemeSetArgs, Timer } from 'claude-code'

import type { Owl } from '../types'
import { makeColors } from './make-colors.js'

// Deep navy night with Night Owl's soft blue, purple, green and amber accents.
const { theme, problems } = makeColors({
  label: 'Night Owl Dark',
  only: 'dark',
  roles: { accent: '#82aaff', danger: '#ef5350', success: '#addb67', warning: '#ffcb8b', pro: '#c792ea' },
  dark: {
    gray: {
      anchors: {
        'surface-0': '#000d1a',
        'surface-1': '#021628',
        'surface-2': '#03192d',
        'surface-3': '#061f36',
        'text-primary': '#d6deeb',
        'text-secondary': '#a7bcd3',
        'text-muted': '#8aa1b8',
      },
    },
  },
  codeTheme: { dark: 'night-owl' },
})

const LOOK: ThemeSetArgs = { colors: theme }

// How long the owl keeps saying "done" before it dozes off.
const IDLE_AFTER_MS = 60_000

const IDLE_OWL: Owl = { mood: 'idle', tools: 0, seconds: 0 }
const owl = atom({ plugin: 'clowl', key: 'owl' } as const, IDLE_OWL)

function toolCalls(count: number): string {
  return `${count} tool ${count === 1 ? 'call' : 'calls'}`
}

function describe(o: Owl): string {
  if (o.mood === 'working') {
    return toolCalls(o.tools)
  }
  if (o.mood === 'done') {
    return `${o.seconds}s, ${toolCalls(o.tools)}`
  }

  return ''
}

type Fs = {
  fs: {
    write: (path: string, text: string) => Promise<void>
    read: (path: string) => Promise<unknown>
  }
}

// What the desktop overlay needs to list and open this session; unset when it could not start.
type OverlaySeat = { file: string; hostId: string; pid: string; folder: string }
let seat: OverlaySeat | undefined
let title = ''

// One line per field, so the overlay reads it without a JSON parser.
function oneLine(text: string, max: number): string {
  return text.replace(/\s+/g, ' ').trim().slice(0, max)
}

async function tellOverlay($: Fs, o: Owl): Promise<void> {
  if (seat === undefined) {
    return
  }
  const lines = [seat.hostId, seat.pid, o.mood, describe(o), seat.folder, title]
  try {
    await $.fs.write(seat.file, lines.join('\n'))
  } catch {
    // The overlay is a nicety; never let it break a turn.
  }
}

// After a reload or restart, keep the title this session already had.
async function readSavedTitle($: Fs, file: string): Promise<string> {
  try {
    const text = await $.fs.read(file)
    return typeof text === 'string' ? (text.split('\n')[5] ?? '') : ''
  } catch {
    return ''
  }
}

export const register: Register = on => {
  let startedAt = 0
  let idleTimer: Timer | undefined

  on('session.start', async ($, e, next) => {
    const unpainted = problems.find(line => line.startsWith("Desktop won't paint"))

    if (unpainted !== undefined) {
      $.ui.toast(unpainted)
    }
    const set = await $.theme.set(LOOK)

    if (!set.isDrawn) {
      $.ui.status(set.reason)
    }

    // Windows only: launch.ps1 starts the always-on-top owl (once per login) and prints
    // its sessions folder, this session's desktop id and the engine's process id (its parent).
    try {
      const launched = await $.process.run(
        ['powershell.exe', '-NoProfile', '-File', `${$.plugin.root}/overlay/launch.ps1`],
        { timeoutMs: 15_000 },
      )
      const [dir = '', hostId = '', pid = ''] = launched.stdout.trim().split(/\r?\n/)
      if (launched.exitCode === 0 && dir !== '') {
        const file = `${dir}/${await $.session.id()}.txt`
        const cwd = await $.session.cwd()
        seat = { file, hostId, pid, folder: cwd.split(/[\\/]/).filter(Boolean).pop() ?? cwd }
        title = await readSavedTitle($, file)
      }
    } catch {
      seat = undefined
    }
    await tellOverlay($, await read($, owl))

    return next(e)
  })

  on('prompt.submit', async ($, e, next) => {
    if (title === '' && e.isMeta !== true && e.command === undefined) {
      title = oneLine(e.text, 60)
    }
    idleTimer?.cancel()
    startedAt = await $.clock.now()
    await tellOverlay($, await update($, owl, (): Owl => ({ mood: 'working', tools: 0, seconds: 0 })))

    return next(e)
  })


  on('tool.call', async ($, e, next) => {
    await tellOverlay($, await update($, owl, o => (o.mood === 'working' ? { ...o, tools: o.tools + 1 } : o)))

    return next(e)
  })

  on('turn.complete', async ($, e, next) => {
    // A subagent finishing is not the main turn finishing.
    if (e.agentId !== undefined) {
      return next(e)
    }
    const seconds = Math.round(((await $.clock.now()) - startedAt) / 1000)
    await tellOverlay($, await update($, owl, (o): Owl => ({ ...o, mood: 'done', seconds })))

    idleTimer?.cancel()
    idleTimer = $.clock.after(IDLE_AFTER_MS, () => {
      void update($, owl, (o): Owl => (o.mood === 'done' ? { ...o, mood: 'idle' } : o)).then(o => tellOverlay($, o))
    })

    return next(e)
  })
}
