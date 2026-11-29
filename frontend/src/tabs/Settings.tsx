import { useEffect, useState } from 'react'
import { post, put } from '../api/client'
import { useQueryClient } from '@tanstack/react-query'
import { clearOutbox } from '../lib/localdb'
import { useAction, usePerson, usePregnancy } from '../api/hooks'
import type { Person } from '../api/types'
import { MenuItem, SecHead } from '../ui/bits'
import { useApp, usePages, useSheet, useToast } from '../ui/shell'
import { AppVersionSection, PinSection } from '../pages/Account'
import { useDrive } from '../pages/Drive'
import { alarmProblems, alarmStatus, getSound, minutesToTime, openAlarmSettings, quietEndsAt, setAlarmVolume, setSound, testAlarm, timeToMinutes, type AlarmStatus, type SoundSettings } from '../lib/reminders'
import { Choice, Switch } from '../ui/bits'
import { fmt } from '../lib/util'

export function SettingsTab() {
  const { signOut } = useApp()
  const { open } = usePages()
  const sheet = useSheet()
  const toast = useToast()
  const person = usePerson()
  const preg = usePregnancy()
  const drive = useDrive()
  const [st, setSt] = useState<AlarmStatus | null>(null)
  useEffect(() => {
    const load = () => { alarmStatus().then(setSt).catch(() => {}) }
    load()
    const onVis = () => { if (document.visibilityState === 'visible') load() }
    document.addEventListener('visibilitychange', onVis)
    return () => document.removeEventListener('visibilitychange', onVis)
  }, [])

  return (
    <>
      <header className="top"><div><small>Amma</small><h1>Settings</h1></div></header>

      <div className="prof">
        <div className="avatar">{(person.data?.name ?? 'A')[0]?.toUpperCase()}</div>
        <h2>{person.data?.name ?? ' '}</h2>
        <p className="small muted" style={{ marginTop: 4 }}>{person.data?.phone ? `Signed in on this phone as ${person.data.phone}` : ''}</p>
        {person.data?.pinLogin && <button className="btn sm ghost" style={{ marginTop: 12 }} onClick={() => sheet.open(<NameForm p={person.data!} />)}>Change my name</button>}
      </div>

      <SecHead title="Reminders" />
      <div className="menu">
        <MenuItem c="c-sky" i="bell" label="Edit reminders & times" onClick={() => open('reminders')} />
        <MenuItem c="c-lav" i="spark" label="Test alarm (rings in 10 seconds)" onClick={async () => toast((await testAlarm(10)) ? '🔔 Lock your phone now — the alarm rings in 10 seconds' : 'Test alarms work in the Android app')} />
      </div>
      <QuietTime />
      {st && <AlarmCheck st={st} refresh={() => setTimeout(() => alarmStatus().then(setSt), 800)} />}

      <SecHead title="Photos" />
      <div className="menu">
        <MenuItem c="c-sage" i="image" label={drive.data?.connected ? `Google Drive · connected` : 'Save photos to Google Drive'} onClick={() => open('drive')} />
      </div>

      <SecHead title="Pregnancy" />
      <div className="menu">
        <MenuItem c="c-blush" i="heart" label={preg.data ? `Due date · ${fmt(preg.data.edd)}` : 'Pregnancy dates'} onClick={() => open('pregnancy')} />
      </div>

      <PinSection />
      <AppVersionSection />

      <SecHead title="Account" />
      <div className="menu">
        <MenuItem c="c-red" i="trash" label="Reset all" onClick={() => sheet.open(<ResetSheet />)} />
        <MenuItem c="c-peach" i="logout" label="Sign out of this phone" onClick={() => sheet.open(
          <>
            <h3>Sign out?</h3>
            <p className="small muted" style={{ margin: '8px 0 18px', lineHeight: 1.5 }}>Reminders stop on this phone until you sign in again. Your data stays safe.</p>
            <button className="btn danger block" onClick={() => { sheet.close(); signOut() }}>Sign out</button>
            <button className="btn ghost block" style={{ marginTop: 10 }} onClick={sheet.close}>Cancel</button>
          </>)} />
      </div>
      <p className="small muted" style={{ textAlign: 'center', marginTop: 20 }}>Made for the two of you 💗</p>
    </>
  )
}

function NameForm({ p }: { p: Person }) {
  const sheet = useSheet()
  const toast = useToast()
  const [name, setName] = useState(p.name)
  const save = useAction((n: string) => put<Person>('/me/person', { name: n }), [['person'], ['day']], () => { sheet.close(); toast('Name saved') })
  return (
    <>
      <h3>Your name</h3>
      <p className="small muted" style={{ marginTop: 4 }}>Shown on the other phone, e.g. "Done by {name || 'Ravi'}".</p>
      <input className="field" style={{ marginTop: 14 }} value={name} maxLength={40} onChange={e => setName(e.target.value)} aria-label="Your name" />
      <button className="btn block" style={{ marginTop: 16 }} onClick={() => (name.trim() ? save.mutate(name.trim()) : toast('Enter your name'))}>Save</button>
    </>
  )
}

const BRAND_TIPS: Record<string, string> = {
  vivo: 'Vivo: Settings → Battery → Background power consumption management → Amma → Allow. Also i Manager → App manager → Autostart → Amma on.',
  iqoo: 'iQOO: Settings → Battery → Background power consumption management → Amma → Allow, and turn on Autostart for Amma.',
  oppo: 'Oppo: Settings → Apps → Amma → Battery usage → Allow background activity and Allow auto launch.',
  realme: 'Realme: Settings → Apps → Amma → Battery usage → Allow background activity and Allow auto launch.',
  oneplus: 'OnePlus: Settings → Apps → Amma → Battery → Don\'t optimise / Unrestricted, and allow auto-launch.',
  xiaomi: 'Xiaomi/Redmi/POCO: Settings → Apps → Manage apps → Amma → Autostart on, and Battery saver → No restrictions.',
  redmi: 'Redmi: Settings → Apps → Manage apps → Amma → Autostart on, and Battery saver → No restrictions.',
  poco: 'POCO: Settings → Apps → Manage apps → Amma → Autostart on, and Battery saver → No restrictions.',
  samsung: 'Samsung: Settings → Apps → Amma → Battery → Unrestricted. Also check Amma is not in "Sleeping apps".',
}

function AlarmCheck({ st, refresh }: { st: AlarmStatus; refresh: () => void }) {
  const rows: [string, boolean, (() => Promise<void>) | null][] = [
    ['Notifications allowed', st.notifications, () => openAlarmSettings('notifications')],
    ['Alarms ring on exact time', st.exact, () => openAlarmSettings('exact')],
    ['Shows over the lock screen', st.fullScreen, () => openAlarmSettings('fullscreen')],
    ['Battery: unrestricted', st.batteryUnrestricted, () => openAlarmSettings('battery')],
    [`Alarm volume ${st.alarmVolumeMax ? Math.round((st.alarmVolume / st.alarmVolumeMax) * 100) : 0}%`, st.alarmVolume > 0, () => setAlarmVolume(70)],
  ]
  const tip = BRAND_TIPS[(st.manufacturer || '').toLowerCase()]
  const ok = alarmProblems(st).length === 0
  return (
    <div className="card" style={{ marginTop: 12 }}>
      <b style={{ fontSize: 14.5 }}>{ok ? '✓ Alarms are set up correctly' : 'Alarm check'}</b>
      {rows.map(([label, good, fix]) => (
        <div key={label} style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', padding: '9px 0', borderTop: '1px solid var(--line)', marginTop: 6 }}>
          <span className="small" style={{ fontWeight: 600, color: good ? 'var(--ink)' : 'var(--red-ink)' }}>{good ? '✓' : '✗'} {label}</span>
          {!good && fix && <button className="btn sm ghost" onClick={async () => { await fix(); refresh() }}>Fix</button>}
        </div>
      ))}
      <p className="small muted" style={{ marginTop: 8, lineHeight: 1.5 }}>
        Reminders ring on the <b>alarm volume</b>, so they sound even when the phone is on silent or vibrate. {st.scheduled} alarms are planned on this phone.
      </p>
      {tip && <p className="small" style={{ marginTop: 8, lineHeight: 1.55, color: 'var(--ink2)', background: 'var(--amber)', borderRadius: 12, padding: '9px 12px' }}>{tip}</p>}
    </div>
  )
}

function ResetSheet() {
  const sheet = useSheet()
  const toast = useToast()
  const qc = useQueryClient()
  const [photos, setPhotos] = useState(false)
  const [sure, setSure] = useState(false)
  const [busy, setBusy] = useState(false)
  const reset = async () => {
    setBusy(true)
    try {
      await clearOutbox()
      await post('/me/reset', { photos })
      await qc.invalidateQueries()
      sheet.close()
      toast('Everything has been reset')
    } catch (e) { toast((e as Error).message) } finally { setBusy(false) }
  }
  return (
    <>
      <h3>Reset all?</h3>
      <p className="small" style={{ margin: '10px 0', lineHeight: 1.6, color: 'var(--ink2)' }}>
        This clears, for <b>both phones</b>:
      </p>
      <ul className="bullets" style={{ marginTop: -4 }}>
        <li>All reminders (they go back to the starter list) and every Done tick</li>
        <li>Weight history</li>
        <li>Checkups and reports</li>
      </ul>
      <p className="small muted" style={{ marginTop: 6, lineHeight: 1.5 }}>Your sign-in, PINs, names, due date and Google Drive connection stay.</p>
      <label className="check-item" style={{ marginTop: 10 }}>
        <input type="checkbox" checked={photos} onChange={e => setPhotos(e.target.checked)} style={{ width: 20, height: 20, accentColor: 'var(--red-ink)' }} />
        <span className="small">Also delete all <b>memory photos</b> (can't be undone)</span>
      </label>
      {!sure
        ? <button className="btn danger block" style={{ marginTop: 16 }} onClick={() => setSure(true)}>Reset all</button>
        : <button className="btn danger block" style={{ marginTop: 16 }} disabled={busy} onClick={reset}>{busy ? 'Resetting…' : `Yes, reset${photos ? ' including photos' : ''}`}</button>}
      <button className="btn ghost block" style={{ marginTop: 10 }} onClick={sheet.close}>Cancel</button>
    </>
  )
}

const fmtTime = (ms: number) => new Date(ms).toLocaleString('en-IN', { weekday: 'short', hour: 'numeric', minute: '2-digit' })

/** Ring length and quiet time — saved on THIS phone only. */
function QuietTime() {
  const toast = useToast()
  const [s, setS] = useState<SoundSettings | null>(null)
  useEffect(() => { getSound().then(setS) }, [])
  if (!s) return null
  const save = async (o: Partial<Omit<SoundSettings, 'quietNow'>>, msg?: string) => {
    const next = await setSound(o)
    if (next) setS(next)
    if (msg) toast(msg)
  }
  const ends = quietEndsAt(s)
  const quietFor = (hours: number) => save({ quietUntil: Date.now() + hours * 3600_000 }, `🌙 Quiet for ${hours} hour${hours > 1 ? 's' : ''}`)
  const untilMorning = () => {
    const d = new Date(); d.setHours(Math.floor(s.dailyEnd / 60), s.dailyEnd % 60, 0, 0)
    if (d.getTime() <= Date.now()) d.setDate(d.getDate() + 1)
    return save({ quietUntil: d.getTime() }, `🌙 Quiet until ${fmtTime(d.getTime())}`)
  }
  return (
    <>
      <SecHead title="Sound & quiet time" />
      <div className="card">
        <b style={{ fontSize: 14.5 }}>{ends ? `🌙 Quiet until ${fmtTime(ends)}` : '🔔 Alarms ring on this phone'}</b>
        <p className="small muted" style={{ marginTop: 4, lineHeight: 1.5 }}>During quiet time reminders appear silently (no sound or vibration). The other phone still rings, so the other person can take care of it.</p>
        {s.quietUntil > Date.now()
          ? <button className="btn block" style={{ marginTop: 12 }} onClick={() => save({ quietUntil: 0 }, '🔔 Alarms are back on')}>Turn quiet off now</button>
          : (
            <div style={{ display: 'flex', gap: 8, marginTop: 12, flexWrap: 'wrap' }}>
              <button className="btn sm ghost" onClick={() => quietFor(1)}>🌙 1 hour</button>
              <button className="btn sm ghost" onClick={() => quietFor(2)}>🌙 2 hours</button>
              <button className="btn sm ghost" onClick={untilMorning}>🌙 Until {minutesToTime(s.dailyEnd)}</button>
            </div>
          )}

        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', padding: '14px 0 6px', borderTop: '1px solid var(--line)', marginTop: 14 }}>
          <span className="small" style={{ fontWeight: 700 }}>Quiet every night</span>
          <Switch on={s.dailyEnabled} label="Quiet every night" onChange={v => save({ dailyEnabled: v }, v ? `🌙 Quiet every night ${minutesToTime(s.dailyStart)}–${minutesToTime(s.dailyEnd)}` : 'Nightly quiet time off')} />
        </div>
        {s.dailyEnabled && (
          <div className="row2">
            <div><label className="label" htmlFor="qS">From</label><input className="field" type="time" id="qS" value={minutesToTime(s.dailyStart)} onChange={e => e.target.value && save({ dailyStart: timeToMinutes(e.target.value) })} /></div>
            <div><label className="label" htmlFor="qE">Until</label><input className="field" type="time" id="qE" value={minutesToTime(s.dailyEnd)} onChange={e => e.target.value && save({ dailyEnd: timeToMinutes(e.target.value) })} /></div>
          </div>
        )}

        <div style={{ borderTop: '1px solid var(--line)', marginTop: 14 }}>
          <span className="label">Alarm rings for</span>
          <Choice value={String(s.ringSeconds)} onChange={v => save({ ringSeconds: Number(v) }, 'Saved')}
            options={[['15', '15 s'], ['30', '30 s'], ['45', '45 s'], ['60', '1 min']]} />
        </div>
      </div>
    </>
  )
}
