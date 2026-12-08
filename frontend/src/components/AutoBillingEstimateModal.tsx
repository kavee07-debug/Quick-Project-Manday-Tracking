import { useEffect, useState } from 'react';
import { api, ApiError } from '../api/client';
import type { ProjectBillingEstimate } from '../api/types';
import { Modal } from './Modal';

const md3 = (n?: number | null) => (n == null ? '—' : n.toLocaleString(undefined, { maximumFractionDigits: 3 }));
const money = (n: number) => n.toLocaleString(undefined, { minimumFractionDigits: 2, maximumFractionDigits: 2 });

/**
 * Auto Billing estimate for a project: Revenue ÷ the Billing Manday Rate of the year in the job code
 * (SOJ26… = 2026), split over every Budget row by its Manday. The server works the figures out; this
 * dialog shows its preview (Apply = false) and saves on confirm — replacing every Budget row's estimate.
 */
export function AutoBillingEstimateModal({ projectId, onClose, onDone }: {
  projectId: number; onClose: () => void; onDone: () => void;
}) {
  const [plan, setPlan] = useState<ProjectBillingEstimate | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let gone = false;
    api.post<ProjectBillingEstimate>(`/projects/${projectId}/billing-estimate`, { apply: false })
      .then((res) => { if (!gone) setPlan(res); })
      .catch((err) => { if (!gone) setError(err instanceof ApiError ? err.message : 'คำนวณไม่สำเร็จ'); });
    return () => { gone = true; };
  }, [projectId]);

  async function apply() {
    setBusy(true);
    setError(null);
    try {
      await api.post<ProjectBillingEstimate>(`/projects/${projectId}/billing-estimate`, { apply: true });
      onDone();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'บันทึกไม่สำเร็จ');
      setBusy(false);
    }
  }

  const changed = plan?.rows.filter((r) => (r.current ?? null) !== (r.next ?? null)).length ?? 0;

  return (
    <Modal title="⚡ Auto ประมาณการ Billing" onClose={onClose} className="modal--wide">
      {!plan && !error && <p className="muted">กำลังคำนวณ…</p>}
      {plan && (
        <>
          <p>
            Revenue <b>{money(plan.revenue)}</b> ÷ Billing Manday Rate ปี <b>{plan.year}</b> (<b>{money(plan.rate)}</b>)
            {' '}= Billing <b>{md3(plan.totalBilling)}</b> Manday
          </p>
          <p className="muted">
            ปันให้รายการ Budget ทุก Task ตามสัดส่วน Manday (รวม {md3(plan.totalManday)} MD) — ทศนิยม 3 ตำแหน่ง ·
            {' '}<b>แทนที่ Billing ประมาณการเดิมของรายการ Budget ทั้งโปรเจกต์</b>
          </p>
          <div style={{ maxHeight: '50vh', overflow: 'auto' }}>
            <table className="table">
              <thead>
                <tr>
                  <th>Task</th>
                  <th>Resource</th>
                  <th className="num">Manday</th>
                  <th className="num">Billing เดิม</th>
                  <th className="num">Billing ใหม่</th>
                </tr>
              </thead>
              <tbody>
                {plan.rows.map((r) => (
                  <tr key={r.mandayEntryId}>
                    <td>{r.taskName}</td>
                    <td>{r.resourceName ?? '—'}</td>
                    <td className="num">{md3(r.manday)}</td>
                    <td className="num muted">{md3(r.current)}</td>
                    <td className="num"><b>{md3(r.next)}</b></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </>
      )}
      {error && <p className="error-text">{error}</p>}
      <div className="form-actions">
        <button type="button" className="btn" onClick={onClose}>ยกเลิก</button>
        <button type="button" className="btn btn--primary" disabled={!plan || busy} onClick={apply}>
          {busy ? 'กำลังบันทึก…' : `บันทึก (${changed.toLocaleString()} รายการเปลี่ยน)`}
        </button>
      </div>
    </Modal>
  );
}
