import { useEffect, useState, type FormEvent } from 'react';
import { api, ApiError } from '../api/client';
import { RESOURCE_POSITIONS, type PositionLevel, type Resource, type ResourceUpsert } from '../api/types';
import { useAuth } from '../auth/AuthContext';
import { Modal } from '../components/Modal';
import { PositionBadge } from '../components/PositionBadge';
import { RefreshButton } from '../components/RefreshButton';
import { askConfirm } from '../components/ConfirmDialog';
import './ResourcePage.scss';

const empty: ResourceUpsert = { code: '', name: '', position: '', isActive: true, positionLevelCode: '' };

export default function ResourcePage() {
  const { isManager, hasRole } = useAuth();
  // Billing KPI is Admin-only for now, so is the flag that feeds it.
  const isAdmin = hasRole('Admin');
  const [savingKpi, setSavingKpi] = useState<number | null>(null);
  const [resources, setResources] = useState<Resource[]>([]);
  const [levels, setLevels] = useState<PositionLevel[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const [editing, setEditing] = useState<Resource | null>(null);
  const [form, setForm] = useState<ResourceUpsert>(empty);
  const [showForm, setShowForm] = useState(false);
  const [formError, setFormError] = useState<string | null>(null);

  async function load() {
    setLoading(true);
    try {
      // includeInactive so the master page shows everything
      const [rs, lv] = await Promise.all([
        api.get<Resource[]>('/resources?includeInactive=true'),
        api.get<PositionLevel[]>('/position-levels'),
      ]);
      setResources(rs);
      setLevels(lv);
      setError(null);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'โหลดข้อมูลไม่สำเร็จ');
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    load();
  }, []);

  function openCreate() {
    setEditing(null);
    setForm(empty);
    setFormError(null);
    setShowForm(true);
  }

  function openEdit(r: Resource) {
    setEditing(r);
    setForm({ code: r.code, name: r.name, position: r.position ?? '', isActive: r.isActive,
      positionLevelCode: r.positionLevelCode ?? '' });
    setFormError(null);
    setShowForm(true);
  }

  async function submit(e: FormEvent) {
    e.preventDefault();
    setFormError(null);
    try {
      if (editing) await api.put(`/resources/${editing.resourceId}`, form);
      else await api.post('/resources', form);
      setShowForm(false);
      await load();
    } catch (err) {
      setFormError(err instanceof ApiError ? err.message : 'บันทึกไม่สำเร็จ');
    }
  }

  /** Ticks / unticks "counts toward Billing KPI" — saved straight away, no form. */
  async function toggleBillingKpi(r: Resource, value: boolean) {
    setSavingKpi(r.resourceId);
    setError(null);
    try {
      const saved = await api.put<Resource>(`/resources/${r.resourceId}/billing-kpi`, { isBillingKpi: value });
      setResources((prev) => prev.map((x) => (x.resourceId === saved.resourceId ? saved : x)));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'บันทึก KPI Billing ไม่สำเร็จ');
    } finally {
      setSavingKpi(null);
    }
  }

  async function remove(r: Resource) {
    if (!await askConfirm(`ลบ resource "${r.name}"?`)) return;
    try {
      await api.del(`/resources/${r.resourceId}`);
      await load();
    } catch (err) {
      alert(err instanceof ApiError ? err.message : 'ลบไม่สำเร็จ');
    }
  }

  return (
    <div className="resources">
      <div className="resources__head">
        <h1>Master Resource</h1>
        <div className="head-actions">
          <RefreshButton onRefresh={load} />
          {isManager && (
            <button className="btn btn--primary" onClick={openCreate}>+ เพิ่ม Resource</button>
          )}
        </div>
      </div>

      {error && <p className="error-text">{error}</p>}

      <div className="card">
        <table className="table">
          <thead>
            <tr>
              <th>Code</th>
              <th>ชื่อ</th>
              <th>Position</th>
              <th>Position Level</th>
              <th>สถานะ</th>
              {isAdmin && (
                <th className="center" title="ติ๊กเพื่อนำ Resource นี้ไปคิด KPI Billing (เป็นคอลัมน์ในหน้า Billing Manday Allocate)">
                  KPI Billing
                </th>
              )}
              <th></th>
            </tr>
          </thead>
          <tbody>
            {loading ? (
              <tr><td colSpan={isAdmin ? 7 : 6} className="muted">กำลังโหลด…</td></tr>
            ) : resources.length === 0 ? (
              <tr><td colSpan={isAdmin ? 7 : 6} className="muted">ยังไม่มี resource</td></tr>
            ) : (
              resources.map((r) => (
                <tr key={r.resourceId}>
                  <td>{r.code}</td>
                  <td>{r.name}</td>
                  <td><PositionBadge position={r.position} /></td>
                  <td>
                    {r.positionLevelCode
                      ? <>{r.positionLevelName ?? r.positionLevelCode} <span className="muted">({r.positionLevelCode})</span></>
                      : <span className="muted">—</span>}
                  </td>
                  <td>
                    <span className={`badge ${r.isActive ? 'badge--actual' : 'badge--adjust'}`}>
                      {r.isActive ? 'Active' : 'Inactive'}
                    </span>
                  </td>
                  {isAdmin && (
                    <td className="center">
                      <input type="checkbox" checked={r.isBillingKpi} disabled={savingKpi === r.resourceId}
                        aria-label={`คิด KPI Billing: ${r.name}`}
                        onChange={(e) => toggleBillingKpi(r, e.target.checked)} />
                    </td>
                  )}
                  <td className="num">
                    {isManager && (
                      <span style={{ display: 'inline-flex', gap: 'var(--space-2)' }}>
                        <button className="btn btn--sm" onClick={() => openEdit(r)}>แก้ไข</button>
                        <button className="btn btn--sm btn--danger" onClick={() => remove(r)}>ลบ</button>
                      </span>
                    )}
                  </td>
                </tr>
              ))
            )}
          </tbody>
        </table>
      </div>

      {showForm && (
        <Modal title={editing ? 'แก้ไข Resource' : 'เพิ่ม Resource'} onClose={() => setShowForm(false)}>
          <form onSubmit={submit}>
            <label className="field-label">Code</label>
            <input className="input" value={form.code}
              onChange={(e) => setForm({ ...form, code: e.target.value })} required />

            <label className="field-label">ชื่อ</label>
            <input className="input" value={form.name}
              onChange={(e) => setForm({ ...form, name: e.target.value })} required />

            <label className="field-label">Position</label>
            <select className="input" value={form.position ?? ''}
              // A level belongs to one position, so a new position starts with no level.
              onChange={(e) => setForm({ ...form, position: e.target.value, positionLevelCode: '' })}>
              <option value="">— ไม่ระบุ —</option>
              {RESOURCE_POSITIONS.map((p) => <option key={p} value={p}>{p}</option>)}
            </select>

            <label className="field-label">Position Level</label>
            {(() => {
              const options = levels.filter((l) => l.position === form.position);
              return (
                <select className="input" value={form.positionLevelCode ?? ''} disabled={!form.position}
                  onChange={(e) => setForm({ ...form, positionLevelCode: e.target.value })}>
                  <option value="">
                    {!form.position ? '— เลือก Position ก่อน —'
                      : options.length === 0 ? `— ยังไม่มี Level ของ ${form.position} —` : '— ไม่ระบุ —'}
                  </option>
                  {options.map((l) => <option key={l.code} value={l.code}>{l.code} — {l.name}</option>)}
                </select>
              );
            })()}

            <label className="resources__check">
              <input type="checkbox" checked={form.isActive}
                onChange={(e) => setForm({ ...form, isActive: e.target.checked })} />
              ใช้งาน (Active)
            </label>

            {formError && <p className="error-text">{formError}</p>}
            <div className="form-actions">
              <button type="button" className="btn" onClick={() => setShowForm(false)}>ยกเลิก</button>
              <button type="submit" className="btn btn--primary">บันทึก</button>
            </div>
          </form>
        </Modal>
      )}
    </div>
  );
}
