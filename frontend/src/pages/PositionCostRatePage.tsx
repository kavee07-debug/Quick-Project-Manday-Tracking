import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { api, ApiError } from '../api/client';
import type { PositionCostRate } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { Modal } from '../components/Modal';
import { RefreshButton } from '../components/RefreshButton';
import { PositionBadge } from '../components/PositionBadge';
import { askConfirm } from '../components/ConfirmDialog';
import { money } from './RevenueMonthlyListPage';
import './BillingPage.scss';

// Timestamps are stored UTC and come back without a designator — add one before parsing.
const fmtDateTime = (iso?: string | null) =>
  iso ? new Date(/[Zz]|[+-]\d\d:?\d\d$/.test(iso) ? iso : `${iso}Z`).toLocaleString('th-TH') : '';

/**
 * Resource Position Cost Rate — unit cost (baht per manday) per position (Dev / SA / PM), not split by
 * year or level. Revenue Monthly's "Calculate Allocate Manday" divides the cost still to book on a job
 * by the person's position rate to get mandays. Everyone can read; only Admin edits.
 */
export default function PositionCostRatePage() {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('Admin');
  const [rates, setRates] = useState<PositionCostRate[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [form, setForm] = useState<{ position: string; rate: string } | null>(null);
  const [formError, setFormError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const load = useCallback(async () => {
    setLoading(true);
    try {
      setRates(await api.get<PositionCostRate[]>('/position-cost-rates'));
      setError(null);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'โหลดข้อมูลไม่สำเร็จ');
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => { load(); }, [load]);

  async function save(e: FormEvent) {
    e.preventDefault();
    if (!form) return;
    const rate = Number(form.rate.replace(/,/g, ''));
    if (!(rate > 0)) { setFormError('Unit Cost Rate ต้องมากกว่า 0'); return; }
    setBusy(true);
    setFormError(null);
    try {
      await api.put<PositionCostRate>(`/position-cost-rates/${form.position}`, { unitCostRate: rate });
      setMessage(`บันทึก Unit Cost Rate ของ ${form.position} = ${money(rate)} บาท/Manday แล้ว`);
      setForm(null);
      await load();
    } catch (err) {
      setFormError(err instanceof ApiError ? err.message : 'บันทึกไม่สำเร็จ');
    } finally {
      setBusy(false);
    }
  }

  async function remove(r: PositionCostRate) {
    if (!await askConfirm(`ลบ Unit Cost Rate ของ ${r.position}? การคำนวณ Allocate Manday จะใช้ตำแหน่งนี้ไม่ได้จนกว่าจะตั้งใหม่`)) return;
    setError(null);
    setMessage(null);
    try {
      await api.del(`/position-cost-rates/${r.position}`);
      setMessage(`ลบ Unit Cost Rate ของ ${r.position} แล้ว`);
      await load();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'ลบไม่สำเร็จ');
    }
  }

  return (
    <div className="billing">
      <div className="section-head">
        <h1 className="billing__title">Resource Position Cost Rate</h1>
        <div className="head-actions"><RefreshButton onRefresh={load} /></div>
      </div>
      <p className="muted billing__hint">
        ต้นทุนต่อ Manday (บาท/Manday) ของแต่ละตำแหน่ง — ไม่แยกตามปี · ใช้ในหน้า Revenue Monthly
        {' '}“Calculate Allocate Manday” เพื่อแปลงต้นทุนที่ต้องลงเพิ่มเป็นจำนวน Manday ของแต่ละคน
        {!isAdmin && ' · แก้ไขได้เฉพาะ Admin'}
      </p>

      {error && <p className="error-text">{error}</p>}
      {message && <p className="billing__ok">✓ {message}</p>}

      <div className="card billing__ratetable">
        <table className="table">
          <thead>
            <tr>
              <th>Position</th>
              <th className="num">Unit Cost Rate (บาท / Manday)</th>
              <th>แก้ไขล่าสุด</th>
              {isAdmin && <th></th>}
            </tr>
          </thead>
          <tbody>
            {loading ? (
              <tr><td colSpan={4} className="muted">กำลังโหลด…</td></tr>
            ) : rates.map((r) => (
              <tr key={r.position}>
                <td><PositionBadge position={r.position} /></td>
                <td className="num">
                  {r.unitCostRate != null ? <b>{money(r.unitCostRate)}</b> : <span className="error-text">ยังไม่ได้ตั้ง</span>}
                </td>
                <td className="muted">{r.updatedBy ?? ''} {fmtDateTime(r.updatedAt)}</td>
                {isAdmin && (
                  <td className="num">
                    <span style={{ display: 'inline-flex', gap: 'var(--space-2)' }}>
                      <button className="btn btn--sm" onClick={() => {
                        setForm({ position: r.position, rate: r.unitCostRate != null ? String(r.unitCostRate) : '' });
                        setFormError(null);
                      }}>{r.unitCostRate != null ? 'แก้ไข' : 'ตั้งค่า'}</button>
                      {r.unitCostRate != null && (
                        <button className="btn btn--sm btn--danger" onClick={() => remove(r)}>ลบ</button>
                      )}
                    </span>
                  </td>
                )}
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {form && (
        <Modal title={`Unit Cost Rate — ${form.position}`} onClose={() => setForm(null)}>
          <form onSubmit={save}>
            <label className="field-label">Unit Cost Rate (บาท / Manday)</label>
            <input className="input" inputMode="decimal" value={form.rate} autoFocus placeholder="เช่น 3500"
              onChange={(e) => setForm({ ...form, rate: e.target.value })} required />
            {formError && <p className="error-text">{formError}</p>}
            <div className="form-actions">
              <button type="button" className="btn" onClick={() => setForm(null)}>ยกเลิก</button>
              <button type="submit" className="btn btn--primary" disabled={busy}>{busy ? 'กำลังบันทึก…' : 'บันทึก'}</button>
            </div>
          </form>
        </Modal>
      )}
    </div>
  );
}
