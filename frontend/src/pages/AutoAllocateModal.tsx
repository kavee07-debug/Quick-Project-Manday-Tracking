import { useEffect, useState, type FormEvent } from 'react';
import { api, ApiError } from '../api/client';
import type {
  BillingBulkAllocateResult, BillingEstimateAllocateResult, BillingLine, BillingResource,
} from '../api/types';
import { Modal } from '../components/Modal';

type Mode = 'formula' | 'fixed' | 'remaining' | 'estimate';

const round3 = (n: number) => Math.round(n * 1000) / 1000;
const fmt3 = (n: number | null | undefined) =>
  n == null ? '—' : n.toLocaleString(undefined, { maximumFractionDigits: 3 });
const PRESETS = ['/2', '/3', '/4', '*0.5', '*0.3', '*0.2'];
const OTHER = 'other';

/**
 * Auto Allocate — writes one target (a KPI resource's cell, or Other) on every selected line:
 *  - formula:   each line's Billing Manday through an operation, e.g. "/2" or "*0.5"
 *  - fixed:     the same value on every line ("=…" formulas allowed)
 *  - remaining: whatever the line still has left, added to the target's current value
 * Locked lines, and (for formula/remaining) lines whose year has no rate, are skipped.
 * The figures are worked out here and previewed before anything is sent.
 *
 * estimate — the one mode that fills several people at once: each line's whole Billing Manday is
 * split by the Billing estimates of its Job/Task (Estimate & Actual > Budget). The server works the
 * split out — the preview is its answer to Apply = false — so preview and result always agree.
 */
export default function AutoAllocateModal({ lines, people, evalFormula, onClose, onDone }: {
  lines: BillingLine[];
  people: BillingResource[];
  evalFormula: (src: string) => number | null;
  onClose: () => void;
  onDone: (message: string) => void;
}) {
  const [target, setTarget] = useState<string>(people[0] ? String(people[0].resourceId) : OTHER);
  const [mode, setMode] = useState<Mode>('formula');
  const [formula, setFormula] = useState('/2');
  const [fixed, setFixed] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [estPlan, setEstPlan] = useState<BillingEstimateAllocateResult | null>(null);
  const [estLoading, setEstLoading] = useState(false);

  // Estimate mode: ask the server for the split (nothing is written) whenever the mode is picked.
  const lineIds = lines.map((r) => r.id).join(',');
  useEffect(() => {
    if (mode !== 'estimate') return;
    let gone = false;
    setEstLoading(true);
    setError(null);
    api.post<BillingEstimateAllocateResult>('/billing/lines/allocate-estimate',
      { ids: lineIds.split(',').map(Number), apply: false })
      .then((res) => { if (!gone) setEstPlan(res); })
      .catch((err) => { if (!gone) setError(err instanceof ApiError ? err.message : 'คำนวณสัดส่วนไม่สำเร็จ'); })
      .finally(() => { if (!gone) setEstLoading(false); });
    return () => { gone = true; };
  }, [mode, lineIds]);

  const current = (r: BillingLine) => (target === OTHER ? r.otherQuantity : r.allocations?.[target]) ?? null;
  const allocated = (r: BillingLine) =>
    round3(Object.values(r.allocations ?? {}).reduce((s, q) => s + q, 0) + (r.otherQuantity ?? 0));

  // The operation the formula mode applies, e.g. "/2"; a leading "=" is tolerated.
  const op = formula.trim().replace(/^=/, '');
  const opValid = /^[*/+\-x×÷]/.test(op) && evalFormula(`1${op}`) != null;
  const fixedRaw = fixed.trim();
  const fixedValue = fixedRaw === '' ? null
    : fixedRaw.startsWith('=') ? evalFormula(fixedRaw.slice(1))
    : Number.isNaN(Number(fixedRaw.replace(/,/g, ''))) ? null : Number(fixedRaw.replace(/,/g, ''));

  /** Each line's outcome: the new value, or why it is skipped. Cheap enough to redo every render. */
  const plan = lines.map((r) => {
    if (r.isAllocLocked) return { r, skip: 'Lock แล้ว' as const, next: null };
    if (mode === 'fixed') {
      return fixedValue == null ? { r, skip: null, next: null } : { r, skip: null, next: round3(fixedValue) };
    }
    if (r.billingManday == null) return { r, skip: 'ไม่มีเรทปีนี้' as const, next: null };
    if (mode === 'formula') {
      const v = opValid ? evalFormula(`(${r.billingManday})${op}`) : null;
      return { r, skip: null, next: v == null ? null : round3(v) };
    }
    // remaining: top the target up by whatever the line has left
    const left = round3(r.billingManday - allocated(r));
    return { r, skip: null, next: round3((current(r) ?? 0) + left) };
  });

  const toApply = plan.filter((p) => !p.skip && p.next != null);
  const skipped = plan.filter((p) => p.skip);
  const targetName = target === OTHER ? 'Other' : people.find((p) => String(p.resourceId) === target)?.name ?? '';
  const inputOk = mode === 'formula' ? opValid : mode === 'fixed' ? fixedValue != null : true;

  const estApply = estPlan?.lines.filter((l) => !l.skip) ?? [];
  const estSkipped = estPlan?.lines.filter((l) => l.skip) ?? [];
  const byId = new Map(lines.map((r) => [r.id, r]));

  async function applyEstimate() {
    setBusy(true);
    setError(null);
    try {
      const res = await api.post<BillingEstimateAllocateResult>('/billing/lines/allocate-estimate',
        { ids: lines.map((r) => r.id), apply: true });
      onDone(`Auto Allocate ตามสัดส่วน Billing ประมาณการแล้ว ${res.updated.toLocaleString()} รายการ`
        + (res.skipped > 0 ? ` (ข้าม ${res.skipped} รายการ)` : ''));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Auto Allocate ไม่สำเร็จ');
      setBusy(false);
    }
  }

  async function apply(e: FormEvent) {
    e.preventDefault();
    if (mode === 'estimate') { if (estApply.length > 0) await applyEstimate(); return; }
    if (toApply.length === 0) return;
    setBusy(true);
    setError(null);
    try {
      const res = await api.post<BillingBulkAllocateResult>('/billing/lines/allocate-bulk', {
        resourceId: target === OTHER ? null : Number(target),
        other: target === OTHER,
        items: toApply.map((p) => ({ lineId: p.r.id, quantity: p.next })),
      });
      onDone(`Auto Allocate ให้ ${targetName} แล้ว ${res.updated.toLocaleString()} รายการ`
        + (res.skipped + skipped.length > 0 ? ` (ข้าม ${res.skipped + skipped.length} รายการ)` : ''));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Auto Allocate ไม่สำเร็จ');
      setBusy(false);
    }
  }

  return (
    <Modal title={`⚡ Auto Allocate — ${lines.length.toLocaleString()} รายการที่เลือก`} onClose={onClose}
      className="modal--wide">
      <form onSubmit={apply} className="autoalloc">
        {mode !== 'estimate' && (
          <>
            <label className="field-label">Assign ให้ (ครั้งละ 1 Resource)</label>
            <select className="input" value={target} onChange={(e) => setTarget(e.target.value)}>
              {people.map((p) => (
                <option key={p.resourceId} value={p.resourceId}>{p.name}{p.position ? ` (${p.position})` : ''}</option>
              ))}
              <option value={OTHER}>Other (นอกเหนือ Resource ในระบบ)</option>
            </select>
          </>
        )}

        <label className="field-label">วิธีคำนวณ</label>
        <div className="autoalloc__modes">
          <label className="autoalloc__mode">
            <input type="radio" name="mode" checked={mode === 'formula'} onChange={() => setMode('formula')} />
            สูตรจาก Billing Manday ของแต่ละบรรทัด
          </label>
          <label className="autoalloc__mode">
            <input type="radio" name="mode" checked={mode === 'fixed'} onChange={() => setMode('fixed')} />
            Fix ค่า (เท่ากันทุกบรรทัด)
          </label>
          <label className="autoalloc__mode">
            <input type="radio" name="mode" checked={mode === 'remaining'} onChange={() => setMode('remaining')} />
            ใส่คงเหลือทั้งหมดของบรรทัด
          </label>
          <label className="autoalloc__mode">
            <input type="radio" name="mode" checked={mode === 'estimate'} onChange={() => setMode('estimate')} />
            ตามสัดส่วน Billing ประมาณการ (ทุกคนพร้อมกัน)
          </label>
        </div>

        {mode === 'formula' && (
          <>
            <div className="autoalloc__row">
              <span className="muted">Billing Manday</span>
              <input className={`input autoalloc__op${opValid ? '' : ' is-error'}`} value={formula} autoFocus
                placeholder="/2 หรือ *0.5" onChange={(e) => setFormula(e.target.value)} />
            </div>
            <div className="autoalloc__presets">
              {PRESETS.map((p) => (
                <button key={p} type="button" className={`btn btn--sm${formula === p ? ' btn--primary' : ''}`}
                  onClick={() => setFormula(p)}>{p}</button>
              ))}
            </div>
            {!opValid && <p className="error-text">สูตรต้องขึ้นต้นด้วยเครื่องหมาย เช่น /2, *0.5, *0.25</p>}
          </>
        )}
        {mode === 'fixed' && (
          <>
            <input className={`input${fixedRaw && fixedValue == null ? ' is-error' : ''}`} value={fixed} autoFocus
              placeholder="เช่น 0.5 หรือ =1/3" onChange={(e) => setFixed(e.target.value)} />
            {fixedRaw && fixedValue == null && <p className="error-text">ตัวเลข / สูตรไม่ถูกต้อง</p>}
          </>
        )}
        {mode === 'remaining' && (
          <p className="muted autoalloc__note">
            ค่าใหม่ = ค่าเดิมของ {targetName} + คงเหลือของบรรทัด — บรรทัดจะ Allocate ครบพอดี
          </p>
        )}

        {mode === 'estimate' && (
          <>
            <p className="muted autoalloc__note">
              แบ่ง Billing Manday ทั้งบรรทัดให้ทุกคนตามสัดส่วน Billing ประมาณการ (Project Detail › Estimate &amp; Actual ›
              รายการ Budget) ของ Job + Project Task เดียวกัน — ถ้า Task นั้นไม่มีประมาณการ ใช้ของทั้ง Job ·
              คนที่ไม่ได้คิด KPI Billing รวมไปที่ Other · <b>แทนที่การ Allocate เดิมทั้งบรรทัด</b> ให้ครบพอดี
            </p>
            <div className="autoalloc__preview">
              {estLoading ? <p className="muted">กำลังคำนวณ…</p> : (
                <table className="table">
                  <thead>
                    <tr>
                      <th>Document No.</th>
                      <th>Job / Task</th>
                      <th className="num">Billing Manday</th>
                      <th>แบ่งให้</th>
                    </tr>
                  </thead>
                  <tbody>
                    {(estPlan?.lines ?? []).slice(0, 50).map((p) => {
                      const r = byId.get(p.lineId);
                      return (
                        <tr key={p.lineId} className={p.skip ? 'muted' : undefined}>
                          <td className="nowrap">{r?.documentNo}</td>
                          <td className="nowrap">{r?.projectNo ?? '—'} / {r?.projectTaskNo ?? '—'}</td>
                          <td className="num">{fmt3(r?.billingManday)}</td>
                          <td>
                            {p.skip ? <span className="muted">ข้าม — {p.skip}</span> : (
                              <>
                                {p.shares.map((s) => (
                                  <div key={`${s.resourceId ?? 'o'}`} title={`ประมาณการ ${fmt3(s.estimate)}`}>
                                    {s.name}: <b>{fmt3(s.quantity)}</b>
                                  </div>
                                ))}
                                <span className="muted">ตาม {p.basis}</span>
                              </>
                            )}
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              )}
              {(estPlan?.lines.length ?? 0) > 50 && (
                <p className="muted">… และอีก {(estPlan!.lines.length - 50).toLocaleString()} รายการ</p>
              )}
            </div>
            <p className="autoalloc__summary">
              จะ Allocate ตามสัดส่วน {estApply.length.toLocaleString()} รายการ
              {estSkipped.length > 0 && <span className="muted"> · ข้าม {estSkipped.length} รายการ</span>}
            </p>
          </>
        )}

        {mode !== 'estimate' && (<>
        <div className="autoalloc__preview">
          <table className="table">
            <thead>
              <tr>
                <th>Document No.</th>
                <th>Job</th>
                <th className="num">Billing Manday</th>
                <th className="num">{targetName} เดิม</th>
                <th className="num">{targetName} ใหม่</th>
              </tr>
            </thead>
            <tbody>
              {plan.slice(0, 50).map(({ r, skip, next }) => (
                <tr key={r.id} className={skip ? 'muted' : undefined}>
                  <td className="nowrap">{r.documentNo}</td>
                  <td className="nowrap">{r.projectNo ?? '—'}</td>
                  <td className="num">{fmt3(r.billingManday)}</td>
                  <td className="num">{fmt3(current(r))}</td>
                  <td className="num">{skip ? <span className="muted">ข้าม — {skip}</span> : <b>{fmt3(next)}</b>}</td>
                </tr>
              ))}
            </tbody>
          </table>
          {plan.length > 50 && <p className="muted">… และอีก {(plan.length - 50).toLocaleString()} รายการ</p>}
        </div>

        <p className="autoalloc__summary">
          จะ Assign ให้ <b>{targetName}</b> {toApply.length.toLocaleString()} รายการ
          {skipped.length > 0 && <span className="muted"> · ข้าม {skipped.length} รายการ (Lock แล้ว / ไม่มีเรท)</span>}
          {' '}— <span className="muted">ค่าเดิมของ {targetName} ในบรรทัดเหล่านี้จะถูกแทนที่ คนอื่นไม่เปลี่ยน</span>
        </p>
        </>)}

        {error && <p className="error-text">{error}</p>}
        <div className="form-actions">
          <button type="button" className="btn" onClick={onClose}>ยกเลิก</button>
          {mode === 'estimate' ? (
            <button type="submit" className="btn btn--primary" disabled={busy || estLoading || estApply.length === 0}>
              {busy ? 'กำลัง Allocate…' : `⚡ Allocate ตามสัดส่วน ${estApply.length.toLocaleString()} รายการ`}
            </button>
          ) : (
            <button type="submit" className="btn btn--primary" disabled={busy || !inputOk || toApply.length === 0}>
              {busy ? 'กำลัง Allocate…' : `⚡ Allocate ${toApply.length.toLocaleString()} รายการ`}
            </button>
          )}
        </div>
      </form>
    </Modal>
  );
}
