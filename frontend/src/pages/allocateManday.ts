// Calculate Allocate Manday to Est. Revenue — the pure calculation behind RevenueAllocatePage.
//
// Per job:   cost to book = (Est.% − current %) / 100 × BC estimate cost
// Per person: cost = job cost × share% / 100;  manday = cost ÷ the position's unit cost rate,
//             rounded UP to 1 hour (0.125 MD) so the job reaches its Est. Revenue.
// Day plan:  working days = Mon–Fri between Start and End (no holiday calendar yet). Each person
//            books at most 1 MD per day across all jobs; jobs are filled in Job No. order from the
//            first day onwards. Whatever does not fit in the range is reported as "not allocated".

import type { RevenueAllocateJob, RevenueAllocatePerson, RevenueAllocateResource } from '../api/types';

export const HOUR_MD = 0.125;
const EPS = 1e-9;

export const round2 = (n: number) => Math.round((n + Number.EPSILON) * 100) / 100;
const round3 = (n: number) => Math.round((n + Number.EPSILON) * 1000) / 1000;

/** yyyy-mm-dd of each Monday–Friday from start to end (inclusive). Empty when the range is invalid. */
export function workingDays(start: string, end: string): string[] {
  const s = Date.parse(`${start}T00:00:00Z`), e = Date.parse(`${end}T00:00:00Z`);
  if (Number.isNaN(s) || Number.isNaN(e) || e < s) return [];
  const days: string[] = [];
  for (let t = s; t <= e && days.length < 2000; t += 86_400_000) {
    const wd = new Date(t).getUTCDay();
    if (wd !== 0 && wd !== 6) days.push(new Date(t).toISOString().slice(0, 10));
  }
  return days;
}

export interface PersonCalc {
  resourceId: number;
  name: string;
  position?: string | null;
  rate?: number | null;
  sharePct: number;
  cost: number;
  manday: number | null;          // null = no position / no rate
  problem?: string;
  typed?: boolean;                // Manday typed in by the user (not worked out from %)
}

export interface JobCalc {
  job: RevenueAllocateJob;
  costGap: number | null;         // null = no BC estimate cost
  shareTotal: number;
  people: PersonCalc[];
  mandayTotal: number;
  warnings: string[];
}

export interface PlanRow {
  resourceId: number;
  name: string;
  position?: string | null;
  jobNo: string;
  jobName?: string | null;
  rate?: number | null;
  sharePct: number;
  cost: number;
  manday: number;
  perDay: Record<string, number>;
  unallocated: number;
}

export interface AllocateResult {
  days: string[];
  jobs: JobCalc[];
  rows: PlanRow[];                 // person × job, ordered by person name then job no
  dayTotals: Record<number, Record<string, number>>;   // resourceId -> day -> MD
  warnings: string[];
}

export function calculate(
  jobs: RevenueAllocateJob[],
  peopleByJob: Record<string, RevenueAllocatePerson[]>,
  included: Record<string, boolean>,
  resources: RevenueAllocateResource[],
  rateByPosition: Record<string, number | null | undefined>,
  start: string,
  end: string,
): AllocateResult {
  const days = workingDays(start, end);
  const resById = new Map(resources.map((r) => [r.resourceId, r]));
  const warnings: string[] = [];
  if (days.length === 0) warnings.push('ช่วงวันที่ไม่ถูกต้อง หรือไม่มีวันทำงาน (จันทร์–ศุกร์) ในช่วงนี้');

  const jobCalcs: JobCalc[] = jobs.filter((j) => included[j.jobNo]).map((job) => {
    const w: string[] = [];
    const costGap = job.estimateCost != null ? round2((job.targetAct - job.currentAct) / 100 * job.estimateCost) : null;
    if (costGap == null) w.push(job.costError ?? 'ไม่มีต้นทุนประมาณการจาก BC');
    const people = (peopleByJob[job.jobNo] ?? []).map((p): PersonCalc => {
      const r = resById.get(p.resourceId);
      const rate = r?.position ? rateByPosition[r.position] ?? null : null;
      let cost = costGap != null ? round2(costGap * p.sharePct / 100) : 0;
      let manday: number | null = null, problem: string | undefined;
      const typed = p.manday != null;
      if (!r?.position) problem = 'Resource ไม่มี Position';
      else if (!rate || rate <= 0) problem = `ยังไม่ได้ตั้ง Unit Cost Rate ของ ${r.position}`;
      else if (typed) { manday = p.manday!; cost = round2(manday * rate); }   // typed in: used as is
      else manday = cost > 0 ? Math.ceil(cost / rate / HOUR_MD - EPS) * HOUR_MD : 0;
      // A typed-in Manday shows the share of the job's cost it actually covers.
      const sharePct = typed && rate && costGap ? round2(cost / costGap * 100) : p.sharePct;
      return { resourceId: p.resourceId, name: r?.name ?? `#${p.resourceId}`, position: r?.position, rate, sharePct, cost, manday, problem, typed };
    });
    const shareTotal = round2(people.reduce((s, p) => s + p.sharePct, 0));
    if (people.length === 0) w.push('ยังไม่ได้เลือกผู้รับผิดชอบ');
    else if (people.some((p) => p.typed) && costGap != null) {
      // With typed-in Mandays the % rarely adds to exactly 100 — what matters is the cost they cover.
      // cost of the mandays actually planned (MD × rate) — not the %-based figure, which carries rounding.
      const covered = round2(people.reduce((s, p) => s + (p.manday != null && p.rate ? p.manday * p.rate : 0), 0));
      if (covered < costGap - 0.01) w.push(`ต้นทุนรวม ${covered.toLocaleString()} ยังไม่ถึงยอดที่ต้องลง ${costGap.toLocaleString()} (ขาด ${round2(costGap - covered).toLocaleString()})`);
    } else if (Math.abs(shareTotal - 100) > 0.001) w.push(`สัดส่วนรวม ${shareTotal}% (ต้องเท่ากับ 100%)`);
    for (const p of people) if (p.problem) w.push(`${p.name}: ${p.problem}`);
    const mandayTotal = round3(people.reduce((s, p) => s + (p.manday ?? 0), 0));
    return { job, costGap, shareTotal, people, mandayTotal, warnings: w };
  });

  // Day plan per person: fill 1 MD per day, jobs in Job No. order.
  const byPerson = new Map<number, { name: string; position?: string | null; items: { jc: JobCalc; p: PersonCalc }[] }>();
  for (const jc of [...jobCalcs].sort((a, b) => a.job.jobNo.localeCompare(b.job.jobNo))) {
    for (const p of jc.people) {
      if (!p.manday || p.manday <= 0) continue;
      const entry = byPerson.get(p.resourceId) ?? { name: p.name, position: p.position, items: [] };
      entry.items.push({ jc, p });
      byPerson.set(p.resourceId, entry);
    }
  }

  const rows: PlanRow[] = [];
  const dayTotals: Record<number, Record<string, number>> = {};
  for (const [resourceId, entry] of [...byPerson.entries()].sort((a, b) => a[1].name.localeCompare(b[1].name, 'th'))) {
    const used: Record<string, number> = {};
    let dayIdx = 0;
    for (const { jc, p } of entry.items) {
      let left = p.manday!;
      const perDay: Record<string, number> = {};
      while (left > EPS && dayIdx < days.length) {
        const d = days[dayIdx];
        const free = 1 - (used[d] ?? 0);
        if (free <= EPS) { dayIdx++; continue; }
        const take = Math.min(free, left);
        perDay[d] = round3((perDay[d] ?? 0) + take);
        used[d] = round3((used[d] ?? 0) + take);
        left = round3(left - take);
        if (1 - used[d] <= EPS) dayIdx++;
      }
      rows.push({
        resourceId, name: entry.name, position: entry.position, jobNo: jc.job.jobNo, jobName: jc.job.jobName,
        rate: p.rate, sharePct: p.sharePct, cost: p.cost, manday: p.manday!, perDay, unallocated: round3(left),
      });
      if (left > EPS) warnings.push(`${entry.name}: ${jc.job.jobNo} ลงไม่ครบ ${round3(left)} MD — วันทำงานในช่วงไม่พอ`);
    }
    dayTotals[resourceId] = used;
  }

  for (const jc of jobCalcs) for (const w of jc.warnings) warnings.push(`${jc.job.jobNo}: ${w}`);
  return { days, jobs: jobCalcs, rows, dayTotals, warnings };
}

/** Equal shares that add up to exactly 100 (2 dp; the remainder goes to the first person). */
export function equalShares(ids: number[]): RevenueAllocatePerson[] {
  if (ids.length === 0) return [];
  const each = Math.floor(10000 / ids.length) / 100;
  const shares = ids.map((resourceId) => ({ resourceId, sharePct: each }));
  shares[0].sharePct = round2(100 - each * (ids.length - 1));
  return shares;
}


// Spread 	otal % over the people in proportion to weights (equal when all weights are 0),
// 2 dp, the rounding remainder on the largest share — the result adds up to 	otal exactly.
function spread(ids: number[], weights: number[], total: number): number[] {
  if (ids.length === 0) return [];
  const sum = weights.reduce((s, w) => s + w, 0);
  const raw = weights.map((w) => (sum > 0 ? (w / sum) * total : total / ids.length));
  const out = raw.map(round2);
  const rem = round2(total - out.reduce((s, v) => s + v, 0));
  if (rem !== 0) {
    const big = out.indexOf(Math.max(...out));
    out[big] = round2(out[big] + rem);
  }
  return out;
}

/**
 * Re-spreads the job's % so it adds up to 100 again: person `keep` (the one just edited; -1 = none)
 * and everyone with a typed-in Manday stay as they are; the remaining % goes to the other people in
 * proportion to what they already have (equally when they all have 0).
 */
export function rebalanceOthers(list: RevenueAllocatePerson[], keep: number): RevenueAllocatePerson[] {
  const fixed = (p: RevenueAllocatePerson, i: number) => i === keep || p.manday != null;
  const free = list.map((p, i) => ({ p, i })).filter((x) => !fixed(x.p, x.i));
  if (free.length === 0) return list;
  const taken = list.reduce((s, p, i) => s + (fixed(p, i) ? p.sharePct : 0), 0);
  const shares = spread(free.map((x) => x.p.resourceId), free.map((x) => x.p.sharePct), Math.max(0, round2(100 - taken)));
  const next = list.map((p) => ({ ...p }));
  free.forEach((x, k) => { next[x.i].sharePct = shares[k]; });
  return next;
}

/** Sets person `index` to `value` % (dropping any typed-in Manday); `rebalance` re-spreads the others. */
export function setShare(list: RevenueAllocatePerson[], index: number, value: number, rebalance: boolean): RevenueAllocatePerson[] {
  const v = Math.min(100, Math.max(0, round2(value)));
  const next = list.map((p, i) => (i === index ? { ...p, sharePct: v, manday: null } : p));
  return rebalance ? rebalanceOthers(next, index) : next;
}

/**
 * Types in person `index`'s Manday: it is used as is (no rounding to the hour) and their % becomes the
 * equivalent share of the job's cost (`share`, worked out by the caller from rate and cost to book).
 */
export function setManday(list: RevenueAllocatePerson[], index: number, manday: number, share: number, rebalance: boolean): RevenueAllocatePerson[] {
  const next = list.map((p, i) => (i === index ? { ...p, manday: round3(Math.max(0, manday)), sharePct: round2(Math.max(0, share)) } : p));
  return rebalance ? rebalanceOthers(next, index) : next;
}

/** Removes person `index`; `rebalance` gives their % to the others (typed-in Mandays stay). */
export function removePerson(list: RevenueAllocatePerson[], index: number, rebalance: boolean): RevenueAllocatePerson[] {
  const rest = list.filter((_, i) => i !== index);
  return rebalance ? rebalanceOthers(rest, -1) : rest;
}

// Kept for callers/tests written against the first version: always rebalance.
export const removeAndRebalance = (list: RevenueAllocatePerson[], index: number) => removePerson(list, index, true);
export const setShareAndRebalance = (list: RevenueAllocatePerson[], index: number, value: number) => setShare(list, index, value, true);