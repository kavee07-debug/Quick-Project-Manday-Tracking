import { Fragment, useCallback, useEffect, useMemo, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { api, ApiError } from '../api/client';
import type { RevenueAllocatePerson, RevenueAllocateSource, TableExportColumn } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { RefreshButton } from '../components/RefreshButton';
import { PositionBadge } from '../components/PositionBadge';
import { money, periodLabel } from './RevenueMonthlyListPage';
import { calculate, equalShares, removePerson, round2, setManday, setShare } from './allocateManday';
import { askConfirm } from '../components/ConfirmDialog';
import './RevenueAllocatePage.scss';

const md = (n?: number | null) => (n == null ? '—' : n.toLocaleString(undefined, { maximumFractionDigits: 3 }));
// Timestamps are stored UTC and come back without a designator — add one before parsing.
const fmtDateTime = (iso?: string | null) =>
  iso ? new Date(/[Zz]|[+-]\d\d:?\d\d$/.test(iso) ? iso : `${iso}Z`).toLocaleString('th-TH') : '';
const pct = (n: number) => `${n.toLocaleString(undefined, { maximumFractionDigits: 2 })}%`;
const WEEKDAY = ['อา', 'จ', 'อ', 'พ', 'พฤ', 'ศ', 'ส'];
const dayHead = (d: string) => {
  const dt = new Date(`${d}T00:00:00Z`);
  return { date: `${d.slice(8, 10)}/${d.slice(5, 7)}`, wd: WEEKDAY[dt.getUTCDay()] };
};
const todayIso = () => {
  const n = new Date();
  return `${n.getFullYear()}-${String(n.getMonth() + 1).padStart(2, '0')}-${String(n.getDate()).padStart(2, '0')}`;
};
// Compact fingerprint of the editable set-up, to tell unsaved changes.
const planKey = (start: string, end: string, included: Record<string, boolean>, people: Record<string, RevenueAllocatePerson[]>,
  costs: Record<string, number | null>) =>
  JSON.stringify([start, end, Object.entries(included).sort(), Object.entries(people).sort(),
    Object.entries(costs).filter(([, v]) => v != null).sort()]);

/** % input that commits on blur / Enter, so the others are rebalanced once — not on every keystroke. */
function ShareInput({ value, onCommit, max = 100, className = 'ralloc__pct', title }: {
  value: number; onCommit: (v: number) => void; max?: number; className?: string; title?: string;
}) {
  const [text, setText] = useState(String(value));
  useEffect(() => { setText(String(value)); }, [value]);
  const commit = () => {
    const v = Number(text.replace(/,/g, ''));
    if (Number.isNaN(v) || v < 0 || v > max) { setText(String(value)); return; }
    if (v !== value) onCommit(v);
  };
  return (
    <input className={`input ${className}`} inputMode="decimal" value={text} title={title}
      onChange={(e) => setText(e.target.value)} onBlur={commit}
      onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); (e.target as HTMLInputElement).blur(); } }} />
  );
}

/** Estimate cost typed in for a job BC has none for; commits on blur / Enter, empty = not set. */
function CostInput({ value, onCommit }: { value: number | null; onCommit: (v: number | null) => void }) {
  const [text, setText] = useState(value != null ? String(value) : '');
  useEffect(() => { setText(value != null ? String(value) : ''); }, [value]);
  const commit = () => {
    const raw = text.replace(/,/g, '').trim();
    if (raw === '') { if (value != null) onCommit(null); return; }
    const v = Number(raw);
    if (Number.isNaN(v) || v <= 0) { setText(value != null ? String(value) : ''); return; }
    if (v !== value) onCommit(Math.round(v * 100) / 100);
  };
  return (
    <input className="input ralloc__cost" inputMode="decimal" placeholder="ต้นทุน (บาท)" value={text}
      onChange={(e) => setText(e.target.value)} onBlur={commit}
      onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); (e.target as HTMLInputElement).blur(); } }} />
  );
}

/** Remaining capacity of a person in the range: green when they can still take more, muted 0 when full. */
function FreeCell({ free }: { free: number }) {
  return free > 0
    ? <b className="ralloc__free">{free.toLocaleString(undefined, { maximumFractionDigits: 3 })}</b>
    : <span className="muted">0</span>;
}

const lastDayOf = (y: number, m: number) => `${y}-${String(m).padStart(2, '0')}-${String(new Date(Date.UTC(y, m, 0)).getUTCDate()).padStart(2, '0')}`;

/**
 * Revenue Monthly › Calculate Allocate Manday to Est. Revenue. For every job whose % Act. was corrected
 * by hand above the imported % in this period, works out how many mandays each chosen person has to book
 * on it — and on which working days between Start and End — so the job's progress reaches the corrected
 * % (Est. Revenue). Pick people and their % per job; the plan recalculates as you edit. View + Excel only.
 */
export default function RevenueAllocatePage() {
  const { id } = useParams();
  const { isManager } = useAuth();
  const [src, setSrc] = useState<RevenueAllocateSource | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [start, setStart] = useState(todayIso());
  const [end, setEnd] = useState('');
  const [people, setPeople] = useState<Record<string, RevenueAllocatePerson[]>>({});
  const [included, setIncluded] = useState<Record<string, boolean>>({});
  // Estimate cost typed in for jobs BC has no Job Planning Cost Estimate for (e.g. hand-keyed lines).
  const [costOverride, setCostOverride] = useState<Record<string, number | null>>({});
  const [exporting, setExporting] = useState(false);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  // Snapshot of what is saved (or the defaults when nothing is) — compared to tell unsaved changes.
  const [savedKey, setSavedKey] = useState('');

  const load = useCallback(async () => {
    setLoading(true);
    try {
      const s = await api.get<RevenueAllocateSource>(`/revenue-monthly/${id}/allocate-manday`);
      const saved = new Map((s.savedPlan?.jobs ?? []).map((j) => [j.jobNo, j]));
      const nextPeople = Object.fromEntries(s.jobs.map((j) => [j.jobNo, saved.get(j.jobNo)?.people ?? j.defaultPeople]));
      const nextCosts = Object.fromEntries(s.jobs.filter((j) => j.estimateCost == null)
        .map((j) => [j.jobNo, saved.get(j.jobNo)?.estimateCost ?? null]));
      const nextIncluded = Object.fromEntries(s.jobs.map((j) => [j.jobNo,
        (j.estimateCost ?? nextCosts[j.jobNo]) != null && (saved.get(j.jobNo)?.included ?? true)]));
      const last = lastDayOf(s.periodYear, s.periodMonth);
      const nextStart = s.savedPlan?.startDate ?? todayIso();
      const nextEnd = s.savedPlan?.endDate ?? (last >= nextStart ? last : nextStart);
      setSrc(s);
      setPeople(nextPeople);
      setIncluded(nextIncluded);
      setCostOverride(nextCosts);
      setStart(nextStart);
      setEnd(nextEnd);
      setSavedKey(planKey(nextStart, nextEnd, nextIncluded, nextPeople, nextCosts));
      setError(null);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'โหลดข้อมูลไม่สำเร็จ');
    } finally {
      setLoading(false);
    }
  }, [id]);

  useEffect(() => { load(); }, [load]);

  const rateByPosition = useMemo(
    () => Object.fromEntries((src?.rates ?? []).map((r) => [r.position, r.unitCostRate])), [src]);
  const resources = useMemo(() => src?.resources ?? [], [src]);
  const activeResources = useMemo(() => resources.filter((r) => r.isActive), [resources]);

  // Jobs with the typed-in estimate cost filled in where BC has none.
  const jobs = useMemo(() => (src?.jobs ?? []).map((j) => (j.estimateCost != null || costOverride[j.jobNo] == null
    ? j : { ...j, estimateCost: costOverride[j.jobNo], costError: null })), [src, costOverride]);

  const result = useMemo(
    () => (src ? calculate(jobs, people, included, resources, rateByPosition, start, end) : null),
    [src, jobs, people, included, resources, rateByPosition, start, end]);

  // MD a person can still take in the range: working days − what the plan already puts on them.
  const freeOf = (resourceId: number) => (result
    ? Math.max(0, Math.round((result.days.length - Object.values(result.dayTotals[resourceId] ?? {}).reduce((s, v) => s + v, 0)) * 1000) / 1000)
    : 0);

  const setJobPeople = (jobNo: string, list: RevenueAllocatePerson[]) => setPeople((p) => ({ ...p, [jobNo]: list }));
  // After an edit: ask whether the other people's % should be re-spread to total 100 again —
  // only when someone can absorb it (people with a typed-in Manday are never changed).
  async function askRebalance(list: RevenueAllocatePerson[], edited: number) {
    if (!list.some((p, k) => k !== edited && p.manday == null)) return false;
    return askConfirm('ต้องการ Allocate % ใหม่ให้คนอื่นใน Job นี้ไหม?\n(ปรับให้รวมเป็น 100% ตามสัดส่วนเดิม — คนที่กรอก Manday เองจะไม่ถูกปรับ)',
      { title: 'Allocate % ใหม่?', okLabel: 'Allocate ใหม่', cancelLabel: 'ไม่ต้อง', tone: 'question' });
  }
  async function onShare(jobNo: string, list: RevenueAllocatePerson[], i: number, v: number) {
    setJobPeople(jobNo, setShare(list, i, v, await askRebalance(list, i)));
  }
  async function onManday(jobNo: string, list: RevenueAllocatePerson[], i: number, v: number, rate: number, costGap: number) {
    const share = rate > 0 && costGap > 0 ? (v * rate) / costGap * 100 : 0;
    setJobPeople(jobNo, setManday(list, i, v, share, await askRebalance(list, i)));
  }
  async function onRemove(jobNo: string, list: RevenueAllocatePerson[], i: number) {
    const rest = list.filter((_, k) => k !== i);
    setJobPeople(jobNo, removePerson(list, i, rest.length > 0 && await askRebalance(rest, -1)));
  }

  const dirty = !!src && planKey(start, end, included, people, costOverride) !== savedKey;

  async function savePlan() {
    if (!src) return;
    setSaving(true);
    setError(null);
    try {
      await api.put(`/revenue-monthly/${id}/allocate-manday/plan`, {
        startDate: start || null, endDate: end || null,
        jobs: src.jobs.map((j) => ({ jobNo: j.jobNo, included: !!included[j.jobNo], people: people[j.jobNo] ?? [],
          estimateCost: j.estimateCost == null ? costOverride[j.jobNo] ?? null : null })),
      });
      setSavedKey(planKey(start, end, included, people, costOverride));
      setMessage('บันทึกแผนแล้ว');
      const s = await api.get<RevenueAllocateSource>(`/revenue-monthly/${id}/allocate-manday`);
      setSrc((cur) => (cur ? { ...cur, savedPlan: s.savedPlan } : s));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'บันทึกไม่สำเร็จ');
    } finally {
      setSaving(false);
    }
  }

  async function resetPlan() {
    if (!src?.savedPlan) return;
    if (!await askConfirm('ล้างแผนที่บันทึกไว้ แล้วกลับไปใช้ค่าเริ่มต้น (คนและสัดส่วนตาม Budget)?', { tone: 'danger' })) return;
    try {
      await api.del(`/revenue-monthly/${id}/allocate-manday/plan`);
      setMessage('ล้างแผนแล้ว — กลับไปใช้ค่าเริ่มต้น');
      await load();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'ล้างแผนไม่สำเร็จ');
    }
  }

  async function doExport() {
    if (!result || !src) return;
    setExporting(true);
    try {
      const columns: TableExportColumn[] = [
        { header: 'Resource', kind: 'Text' }, { header: 'Position', kind: 'Text' },
        { header: 'Job No.', kind: 'Text' }, { header: 'Job Name', kind: 'Text' },
        { header: 'Manday', kind: 'Manday', sum: true },
        ...result.days.map((d): TableExportColumn => ({ header: `${dayHead(d).wd} ${d.slice(8, 10)}/${d.slice(5, 7)}/${d.slice(0, 4)}`, kind: 'Manday', sum: true })),
        { header: 'ลงไม่ครบ (MD)', kind: 'Manday', sum: true },
        { header: 'ลงได้อีก (MD)', kind: 'Manday', sum: true },
      ];
      // 'ลงได้อีก' is per person — written once, on the person's last row.
      const rows = result.rows.map((r, i) => [
        r.name, r.position ?? '', r.jobNo, r.jobName ?? '', r.manday,
        ...result.days.map((d) => r.perDay[d] ?? null), r.unallocated || null,
        result.rows[i + 1]?.resourceId !== r.resourceId ? freeOf(r.resourceId) : null,
      ]);
      const note = `Allocate Manday to Est. Revenue — งวด ${periodLabel(src.periodYear, src.periodMonth)} · ช่วง ${start} ถึง ${end}`
        + ` (จันทร์–ศุกร์ ${result.days.length} วัน)`;
      await api.download(`/revenue-monthly/${id}/allocate-manday/export`,
        `allocate-manday-${src.periodYear}-${String(src.periodMonth).padStart(2, '0')}.xlsx`, { note, columns, rows });
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Export ไม่สำเร็จ');
    } finally {
      setExporting(false);
    }
  }

  if (!isManager) return <p className="error-text">หน้านี้สำหรับ Admin / PM เท่านั้น</p>;
  if (loading && !src) return <p className="muted">กำลังโหลดข้อมูล (ดึงต้นทุนประมาณการจาก BC)…</p>;
  if (!src) return <p className="error-text">{error}</p>;

  return (
    <div className="ralloc">
      <div className="section-head">
        <h1 className="ralloc__title">
          <Link className="ralloc__back" to={`/revenue-monthly/${id}`}>← Revenue Monthly งวด {periodLabel(src.periodYear, src.periodMonth)}</Link>
          <span> / Calculate Allocate Manday to Est. Revenue</span>
        </h1>
        <div className="head-actions">
          <RefreshButton onRefresh={load} />
          {src.savedPlan && (
            <button className="btn btn--sm" onClick={resetPlan} title="ล้างแผนที่บันทึกไว้ กลับไปใช้คนและสัดส่วนตาม Budget">↺ ค่าเริ่มต้น</button>
          )}
          <button className="btn btn--sm btn--primary" onClick={savePlan} disabled={saving || (!dirty && !!src.savedPlan)}
            title="บันทึก Start/End, Job ที่เลือก และคน/สัดส่วนของแต่ละ Job — บันทึกได้แม้สัดส่วนยังไม่ครบ 100%">
            {saving ? 'กำลังบันทึก…' : dirty ? '💾 บันทึกแผน *' : src.savedPlan ? '💾 บันทึกแล้ว' : '💾 บันทึกแผน'}
          </button>
          <button className="btn btn--sm" onClick={doExport} disabled={exporting || !result || result.rows.length === 0}>
            {exporting ? 'กำลัง Export…' : '⬇ Export Excel'}
          </button>
        </div>
      </div>
      <p className="muted ralloc__hint">
        คำนวณ Job ที่แก้ <b>% Act. แบบ Manual</b> สูงกว่า % ปัจจุบัน และ<b>บรรทัดที่เพิ่มเอง</b> (% เดือนก่อน → % เดือนนี้) ·
        {' '}ต้นทุนที่ต้องลงเพิ่ม = (% Est. − % ปัจจุบัน) × ต้นทุนประมาณการจาก BC (Job Planning Cost Estimate, Resource) ·
        {' '}Manday = ต้นทุนส่วนของแต่ละคน ÷ <Link to="/position-cost-rates">Unit Cost Rate ตามตำแหน่ง</Link> (ปัดขึ้นทีละ 1 ชม. = 0.125 MD) ·
        {' '}ลงวันจันทร์–ศุกร์ คนละไม่เกิน 1 MD/วัน เรียง Job จากวันแรก
      </p>
      {error && <p className="error-text">{error}</p>}
      {message && !dirty && <p className="ralloc__ok">✓ {message}</p>}
      {src.savedPlan && (
        <p className="muted ralloc__saved">
          แผนที่บันทึกไว้ โดย {src.savedPlan.updatedBy ?? '—'} เมื่อ {fmtDateTime(src.savedPlan.updatedAt)}
          {dirty && <b className="ralloc__dirty"> · มีการแก้ไขที่ยังไม่ได้บันทึก</b>}
        </p>
      )}

      <div className="card ralloc__controls">
        <label>Start Date <input type="date" className="input" value={start} onChange={(e) => setStart(e.target.value)} /></label>
        <label>End Date <input type="date" className="input" value={end} min={start} onChange={(e) => setEnd(e.target.value)} /></label>
        <span className="muted">วันทำงาน (จันทร์–ศุกร์) <b>{result?.days.length ?? 0}</b> วัน</span>
        <span className="muted">Unit Cost Rate:{' '}
          {src.rates.map((r) => (
            <span key={r.position} className="ralloc__rate">
              {r.position} {r.unitCostRate != null ? money(r.unitCostRate) : <span className="error-text">ยังไม่ตั้ง</span>}
            </span>
          ))}
        </span>
      </div>

      {src.jobs.length === 0 && (
        <div className="card ralloc__empty">
          ไม่มี Job ที่แก้ % Act. แบบ Manual สูงกว่า % ปัจจุบัน หรือบรรทัดที่เพิ่มเองในงวดนี้ — แก้ % หรือเพิ่มบรรทัดในหน้า
          {' '}<Link to={`/revenue-monthly/${id}`}>Revenue Monthly</Link> ก่อน
        </div>
      )}

      {result && result.warnings.length > 0 && (
        <ul className="ralloc__warnings">
          {result.warnings.map((w, i) => <li key={i}>⚠ {w}</li>)}
        </ul>
      )}

      {/* ---- Jobs and who works on them ---- */}
      {result && jobs.map((job) => {
        const jc = result.jobs.find((x) => x.job.jobNo === job.jobNo);
        const list = people[job.jobNo] ?? [];
        const on = !!included[job.jobNo];
        const used = new Set(list.map((p) => p.resourceId));
        return (
          <div key={job.jobNo} className={`card ralloc__job${on ? '' : ' ralloc__job--off'}`}>
            <div className="ralloc__jobhead">
              <label className="ralloc__jobtitle">
                <input type="checkbox" checked={on} disabled={job.estimateCost == null}
                  onChange={(e) => setIncluded((x) => ({ ...x, [job.jobNo]: e.target.checked }))} />
                <b>{job.jobNo}</b> <span>{job.jobName}</span>
                {job.customer && <span className="muted"> · {job.customer}</span>}
                {job.isManual && (
                  <span className="badge badge--orange" title="บรรทัดที่เพิ่มเองในหน้า Revenue Monthly — % ปัจจุบัน = % เดือนก่อน, % Est. = % เดือนนี้">เพิ่มเอง</span>
                )}
              </label>
              {job.projectId
                ? <Link className="muted" to={`/projects/${job.projectId}`}>เปิดโปรเจกต์ →</Link>
                : <span className="muted">ไม่มีโปรเจกต์ในระบบ</span>}
            </div>
            <div className="ralloc__stats">
              <div><span>Revenue</span><b>{job.revenue != null ? money(job.revenue) : '—'}</b></div>
              <div><span>% ปัจจุบัน → % Est.</span><b>{pct(job.currentAct)} → {pct(job.targetAct)}</b></div>
              <div><span>Revenue ที่ต้องเพิ่ม</span><b>{money(job.revenueGap)}</b></div>
              <div><span>ต้นทุนประมาณการ (BC)</span>
                {src.jobs.find((x) => x.jobNo === job.jobNo)?.estimateCost != null
                  ? <b>{money(job.estimateCost)}</b>
                  : (
                    <>
                      <span className="error-text ralloc__costerr">{src.jobs.find((x) => x.jobNo === job.jobNo)?.costError ?? 'ไม่มีใน BC'} — ระบุเอง:</span>
                      <CostInput value={costOverride[job.jobNo] ?? null} onCommit={(v) => {
                        setCostOverride((x) => ({ ...x, [job.jobNo]: v }));
                        setIncluded((x) => ({ ...x, [job.jobNo]: v != null }));
                      }} />
                    </>
                  )}</div>
              <div><span>ต้นทุนที่ต้องลงเพิ่ม</span><b>{jc?.costGap != null ? money(jc.costGap) : '—'}</b></div>
              <div><span>Manday รวม</span><b>{jc ? md(jc.mandayTotal) : '—'}</b></div>
            </div>

            {on && (
              <>
                <table className="table ralloc__people">
                  <thead>
                    <tr>
                      <th>ผู้รับผิดชอบ</th><th>Position</th><th className="num">Unit Cost Rate</th>
                      <th className="num">สัดส่วน %</th><th className="num">Cost</th><th className="num">Manday</th><th></th>
                    </tr>
                  </thead>
                  <tbody>
                    {list.length === 0 && <tr><td colSpan={7} className="muted">ยังไม่มีผู้รับผิดชอบ — กด “+ เพิ่มคน”</td></tr>}
                    {list.map((p, i) => {
                      const calc = jc?.people[i];
                      return (
                        <tr key={`${p.resourceId}-${i}`}>
                          <td>
                            <select className="input" value={p.resourceId}
                              onChange={(e) => setJobPeople(job.jobNo, list.map((x, k) => k === i ? { ...x, resourceId: Number(e.target.value) } : x))}>
                              {resources.filter((r) => r.resourceId === p.resourceId || (r.isActive && !used.has(r.resourceId)))
                                .map((r) => <option key={r.resourceId} value={r.resourceId}>{r.name}</option>)}
                            </select>
                          </td>
                          <td><PositionBadge position={calc?.position} /></td>
                          <td className="num">{calc?.rate != null ? money(calc.rate) : <span className="error-text">{calc?.problem ?? '—'}</span>}</td>
                          <td className="num">
                            <ShareInput value={calc?.sharePct ?? p.sharePct}
                              onCommit={(v) => onShare(job.jobNo, list, i, v)} />
                          </td>
                          <td className="num">{calc ? money(calc.cost) : '—'}</td>
                          <td className="num">
                            {calc?.manday != null && jc?.costGap ? (
                              <ShareInput value={calc.manday} max={9999}
                                className={`ralloc__md${calc.typed ? ' ralloc__md--typed' : ''}`}
                                title={calc.typed ? 'Manday ที่กรอกเอง — ใช้ตามนี้ (แก้ % เพื่อกลับไปคำนวณจาก %)' : 'กรอก Manday เองได้ — ระบบจะคำนวณ % ให้'}
                                onCommit={(v) => onManday(job.jobNo, list, i, v, calc.rate ?? 0, jc.costGap ?? 0)} />
                            ) : <b>{md(calc?.manday)}</b>}
                          </td>
                          <td className="num">
                            <button className="btn btn--sm btn--danger" title="เอาออก — เลือกได้ว่าจะเกลี่ยสัดส่วนให้คนที่เหลือหรือไม่"
                              onClick={() => onRemove(job.jobNo, list, i)}>✕</button>
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                  <tfoot>
                    <tr>
                      <td colSpan={3}>
                        <span className="ralloc__peopleactions">
                          <button className="btn btn--sm" disabled={activeResources.every((r) => used.has(r.resourceId))}
                            onClick={() => {
                              const next = activeResources.find((r) => !used.has(r.resourceId));
                              if (next) setJobPeople(job.jobNo, [...list, { resourceId: next.resourceId, sharePct: 0 }]);
                            }}>+ เพิ่มคน</button>
                          <button className="btn btn--sm" disabled={list.length === 0}
                            onClick={() => setJobPeople(job.jobNo, equalShares(list.map((x) => x.resourceId)))}>แบ่งเท่ากัน</button>
                          <button className="btn btn--sm" disabled={job.defaultPeople.length === 0}
                            title="กลับไปใช้คนและสัดส่วนตาม Budget ในแท็บ Estimate & Actual"
                            onClick={() => setJobPeople(job.jobNo, job.defaultPeople)}>ตาม Budget</button>
                        </span>
                      </td>
                      <td className={`num ${jc && Math.abs(jc.shareTotal - 100) > 0.001 ? 'error-text' : ''}`}>
                        <b>{pct(round2(jc?.shareTotal ?? 0))}</b>
                      </td>
                      <td className="num"><b>{jc ? money(jc.people.reduce((s, x) => s + x.cost, 0)) : ''}</b></td>
                      <td className="num"><b>{jc ? md(jc.mandayTotal) : ''}</b></td>
                      <td></td>
                    </tr>
                  </tfoot>
                </table>
              </>
            )}
          </div>
        );
      })}

      {/* ---- Day-by-day plan ---- */}
      {result && result.rows.length > 0 && (
        <div className="card ralloc__plan">
          <h2 className="ralloc__h2">แผนลง Timesheet รายวัน (Manday)</h2>
          <div className="ralloc__planscroll">
            <table className="table ralloc__grid">
              <thead>
                <tr>
                  <th className="ralloc__sticky">Resource</th>
                  <th>Job</th>
                  <th className="num">MD รวม</th>
                  {result.days.map((d) => {
                    const h = dayHead(d);
                    return <th key={d} className={`num ralloc__day${h.wd === 'จ' ? ' ralloc__day--mon' : ''}`}>{h.wd}<br />{h.date}</th>;
                  })}
                  <th className="num">ลงไม่ครบ</th>
                  <th className="num" title="Manday ที่คนนี้ยังรับเพิ่มได้ในช่วงวันที่ (วันทำงาน − ที่ลงแล้ว)">ลงได้อีก</th>
                </tr>
              </thead>
              <tbody>
                {result.rows.map((r, i) => {
                  const firstOfPerson = i === 0 || result.rows[i - 1].resourceId !== r.resourceId;
                  const lastOfPerson = i === result.rows.length - 1 || result.rows[i + 1].resourceId !== r.resourceId;
                  const personRows = result.rows.filter((x) => x.resourceId === r.resourceId);
                  return (
                    <Fragment key={`${r.resourceId}-${r.jobNo}`}>
                      <tr className={firstOfPerson ? 'ralloc__first' : undefined}>
                        <td className="ralloc__sticky">{firstOfPerson && <><b>{r.name}</b> <PositionBadge position={r.position} /></>}</td>
                        <td className="ralloc__jobcell" title={r.jobName ? `${r.jobNo} — ${r.jobName}` : undefined}>
                          <span className="ralloc__jobno">{r.jobNo}</span>
                          {r.jobName && <span className="ralloc__jobname">{r.jobName}</span>}
                        </td>
                        <td className="num"><b>{md(r.manday)}</b></td>
                        {result.days.map((d) => (
                          <td key={d} className={`num ralloc__cell${r.perDay[d] ? ' ralloc__cell--on' : ''}`}>{r.perDay[d] ? md(r.perDay[d]) : ''}</td>
                        ))}
                        <td className={`num ${r.unallocated ? 'error-text' : 'muted'}`}>{r.unallocated ? md(r.unallocated) : ''}</td>
                        <td className="num">{personRows.length === 1 && <FreeCell free={freeOf(r.resourceId)} />}</td>
                      </tr>
                      {lastOfPerson && personRows.length > 1 && (
                        <tr className="ralloc__total">
                          <td className="ralloc__sticky muted">รวม {r.name}</td>
                          <td></td>
                          <td className="num"><b>{md(personRows.reduce((s, x) => s + x.manday, 0))}</b></td>
                          {result.days.map((d) => {
                            const v = result.dayTotals[r.resourceId]?.[d];
                            return <td key={d} className="num">{v ? md(v) : ''}</td>;
                          })}
                          <td></td>
                          <td className="num"><FreeCell free={freeOf(r.resourceId)} /></td>
                        </tr>
                      )}
                    </Fragment>
                  );
                })}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </div>
  );
}
