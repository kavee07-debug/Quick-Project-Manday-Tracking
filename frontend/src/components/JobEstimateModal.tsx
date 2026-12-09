import { useEffect, useState } from 'react';
import { api, ApiError } from '../api/client';
import type { JobEstimateAction, JobEstimateResult, Resource } from '../api/types';
import { Modal } from './Modal';
import { ConfirmDialog } from './ConfirmDialog';

const md = (n?: number | null) => (n == null ? '—' : n.toLocaleString(undefined, { maximumFractionDigits: 3 }));

const ACTION_BADGE: Record<JobEstimateAction, { cls: string; label: string }> = {
  new: { cls: 'badge--green', label: 'ใหม่' },
  update: { cls: 'badge--blue', label: 'อัปเดต' },
  same: { cls: 'badge--purple', label: 'ไม่เปลี่ยน' },
  skip: { cls: 'badge--orange', label: 'ข้าม' },
};

/**
 * Get Job Estimate: pulls the job's BC Job Planning Cost Estimate (QERP_JobPlanningCostEstimate,
 * Type = Resource, No. ≠ Q99-006) as Budget rows tagged "BC". The server previews (Apply = false);
 * lines with only a resource group (no resource No.) can be given a resource here. Saving adds new
 * lines, updates rows pulled before (their Billing estimate is kept) and removes BC rows whose
 * line is gone from BC. Rows keyed in by hand are not touched.
 */
export function JobEstimateModal({ projectId, resources, onClose, onDone }: {
  projectId: number; resources: Resource[]; onClose: () => void; onDone: () => void;
}) {
  const [plan, setPlan] = useState<JobEstimateResult | null>(null);
  const [picks, setPicks] = useState<Record<string, number | null>>({});
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [replaceManual, setReplaceManual] = useState(false);

  useEffect(() => {
    let gone = false;
    setLoading(true);
    api.post<JobEstimateResult>(`/projects/${projectId}/job-estimate`, { apply: false, resourcePicks: picks })
      .then((res) => { if (!gone) { setPlan(res); setError(null); } })
      .catch((err) => { if (!gone) setError(err instanceof ApiError ? err.message : 'ดึงข้อมูลจาก BC ไม่สำเร็จ'); })
      .finally(() => { if (!gone) setLoading(false); });
    return () => { gone = true; };
  }, [projectId, picks]);

  const [confirming, setConfirming] = useState(false);

  async function apply() {
    setBusy(true);
    setError(null);
    try {
      await api.post<JobEstimateResult>(`/projects/${projectId}/job-estimate`, { apply: true, resourcePicks: picks, replaceManual });
      onDone();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'บันทึกไม่สำเร็จ');
      setBusy(false);
      setConfirming(false);
    }
  }

  const count = (a: JobEstimateAction) => plan?.rows.filter((r) => r.action === a).length ?? 0;
  const added = count('new'), updated = count('update');
  const manualCount = plan?.manual.length ?? 0;
  const removed = (plan?.removed.length ?? 0) + (replaceManual ? manualCount : 0);
  const activeResources = resources.filter((r) => r.isActive);

  return (
    <Modal title="⬇ Get Job Estimate จาก BC" onClose={onClose} className="modal--xwide">
      {!plan && !error && <p className="muted">กำลังดึงข้อมูลจาก BC…</p>}
      {plan && (
        <>
          <p>
            Job <b>{plan.jobNo}</b> · ดึงได้ {plan.fetched.toLocaleString()} บรรทัด → ใช้ Type = Resource{' '}
            {plan.rows.length.toLocaleString()} บรรทัด (ไม่รวม No. Q99-006)
          </p>
          <p className="muted">
            บันทึกเป็นรายการ <b>Budget</b> ที่มีป้าย <span className="badge badge--purple">BC</span> ·
            Get ซ้ำจะอัปเดตรายการเดิม (Billing ประมาณการยังอยู่) · รายการที่บันทึกเองในระบบจะไม่ถูกแตะ ·
            บรรทัดที่มีแค่ Resource Group ให้เลือก Resource ได้
          </p>
          <div style={{ maxHeight: '60vh', overflow: 'auto' }}>
            <table className="table">
              <thead>
                <tr>
                  <th></th>
                  <th>Job Task</th>
                  <th>No.</th>
                  <th>Resource Group</th>
                  <th>Resource</th>
                  <th className="num">Manday เดิม</th>
                  <th className="num">Quantity (BC)</th>
                  <th>Start</th>
                  <th>End</th>
                </tr>
              </thead>
              <tbody>
                {plan.rows.length === 0 && (
                  <tr><td colSpan={9} className="muted">ไม่มีบรรทัด Type = Resource ใน BC</td></tr>
                )}
                {plan.rows.map((r) => (
                  <tr key={r.sourceRef}>
                    <td className="nowrap">
                      <span className={`badge ${ACTION_BADGE[r.action].cls}`}>{ACTION_BADGE[r.action].label}</span>
                      {r.reason && <div className="muted" style={{ fontSize: 'var(--font-size-sm)' }}>{r.reason}</div>}
                    </td>
                    <td className="nowrap">{r.jobTaskNo}</td>
                    <td className="nowrap">{r.resourceNo ?? <span className="muted">—</span>}</td>
                    <td className="nowrap">{r.resourceGroupNo ?? '—'}</td>
                    <td>
                      {r.resourceNo ? (r.resourceName ?? r.description ?? r.resourceNo) : (
                        <select className="input" style={{ minWidth: 180 }} value={r.resourceId ?? ''} disabled={r.action === 'skip' || busy}
                          onChange={(ev) => setPicks((p) => ({ ...p, [r.sourceRef]: ev.target.value ? Number(ev.target.value) : null }))}>
                          <option value="">— ไม่ระบุ —</option>
                          {activeResources.map((x) => <option key={x.resourceId} value={x.resourceId}>{x.name}</option>)}
                        </select>
                      )}
                    </td>
                    <td className="num muted">{md(r.currentManday)}</td>
                    <td className="num"><b>{md(r.quantity)}</b></td>
                    <td className="muted nowrap">{r.startDate ?? '—'}</td>
                    <td className="muted nowrap">{r.endDate ?? '—'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
            {manualCount > 0 && (
              <>
                <p className="error-text">
                  Task เหล่านี้มี Budget ที่บันทึกเองอยู่แล้ว {manualCount.toLocaleString()} รายการ — ถ้าเก็บไว้ Budget จะนับซ้ำกับรายการจาก BC
                </p>
                <label style={{ display: 'flex', gap: 'var(--space-2)', alignItems: 'center' }}>
                  <input type="checkbox" checked={replaceManual} disabled={busy}
                    onChange={(ev) => setReplaceManual(ev.target.checked)} />
                  ลบ Budget ที่บันทึกเองเหล่านี้ (แทนที่ด้วยรายการจาก BC)
                </label>
                <table className="table">
                  <thead><tr><th>Task</th><th>Resource</th><th className="num">Manday</th></tr></thead>
                  <tbody>
                    {plan.manual.map((x) => (
                      <tr key={x.mandayEntryId} className={replaceManual ? 'muted' : undefined}
                        style={replaceManual ? { textDecoration: 'line-through' } : undefined}>
                        <td>{x.taskName}</td><td>{x.resourceName ?? '—'}</td><td className="num">{md(x.manday)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </>
            )}
            {plan.removed.length > 0 && (
              <>
                <p className="error-text">รายการ BC ที่ไม่มีใน BC แล้ว — จะถูกลบ {plan.removed.length.toLocaleString()} รายการ</p>
                <table className="table">
                  <thead><tr><th>Task</th><th>Resource</th><th className="num">Manday</th></tr></thead>
                  <tbody>
                    {plan.removed.map((x) => (
                      <tr key={x.mandayEntryId}>
                        <td>{x.taskName}</td><td>{x.resourceName ?? '—'}</td><td className="num">{md(x.manday)}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </>
            )}
          </div>
        </>
      )}
      {error && <p className="error-text">{error}</p>}
      <div className="form-actions">
        <button type="button" className="btn" onClick={onClose}>ยกเลิก</button>
        <button type="button" className="btn btn--primary"
          disabled={!plan || loading || busy || added + updated + removed === 0} onClick={() => setConfirming(true)}>
          {busy ? 'กำลังบันทึก…' : `บันทึก (ใหม่ ${added} · อัปเดต ${updated} · ลบ ${removed})`}
        </button>
      </div>
      {confirming && plan && (
        <ConfirmDialog title={`ยืนยันบันทึก Job Estimate จาก BC`} okLabel="ยืนยันบันทึก" busy={busy}
          onConfirm={apply} onCancel={() => setConfirming(false)}>
          <p style={{ margin: 0, textAlign: 'center' }}>Job <b>{plan.jobNo}</b></p>
          <ul className="confirm-list">
            <li><span>เพิ่มรายการ Budget ใหม่</span><b>{added.toLocaleString()} รายการ</b></li>
            <li><span>อัปเดตรายการ BC เดิม</span><b>{updated.toLocaleString()} รายการ</b></li>
            {plan.removed.length > 0 && (
              <li className="confirm-list__danger">
                <span>ลบรายการ BC ที่ไม่มีใน BC แล้ว</span><b>{plan.removed.length.toLocaleString()} รายการ</b>
              </li>
            )}
            {replaceManual && manualCount > 0 && (
              <li className="confirm-list__danger">
                <span>ลบ Budget ที่บันทึกเอง</span><b>{manualCount.toLocaleString()} รายการ</b>
              </li>
            )}
          </ul>
          {replaceManual && manualCount > 0 && (
            <p className="confirm-note confirm-note--danger">รายการที่ลบแล้วกู้คืนไม่ได้</p>
          )}
          {!replaceManual && manualCount > 0 && (
            <p className="confirm-note">
              เก็บ Budget ที่บันทึกเองไว้ {manualCount.toLocaleString()} รายการ — Budget จะนับซ้ำกับรายการจาก BC
            </p>
          )}
        </ConfirmDialog>
      )}
    </Modal>
  );
}
