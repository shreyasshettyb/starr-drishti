import { useMemo } from 'react';

function fmtCompactInr(v) {
  const n = Number(v || 0);
  if (n >= 10000000) return `₹${(n / 10000000).toFixed(2)}Cr`;
  if (n >= 100000) return `₹${(n / 100000).toFixed(1)}L`;
  if (n >= 1000) return `₹${(n / 1000).toFixed(1)}k`;
  return `₹${Math.round(n)}`;
}

/**
 * Pure SVG Donut chart for decision distribution.
 */
export function DecisionDonutChart({ claims }) {
  const { segments, total } = useMemo(() => {
    const counts = { approve: 0, partial: 0, query: 0, reject: 0, pending: 0 };
    for (const c of claims) {
      const d = String(c.decision || '').toLowerCase();
      if (d in counts) counts[d] += 1;
      else counts.pending += 1;
    }
    const items = [
      { key: 'approve', label: 'Approve', value: counts.approve, color: 'var(--success)' },
      { key: 'partial', label: 'Partial', value: counts.partial, color: 'var(--warning)' },
      { key: 'query', label: 'Query', value: counts.query, color: 'var(--info)' },
      { key: 'reject', label: 'Reject', value: counts.reject, color: 'var(--danger)' },
      { key: 'pending', label: 'Pending', value: counts.pending, color: 'var(--text-faint)' },
    ].filter((x) => x.value > 0);
    const sum = items.reduce((acc, x) => acc + x.value, 0);
    return { segments: items, total: sum };
  }, [claims]);

  const radius = 38;
  const stroke = 11;
  const circumference = 2 * Math.PI * radius;
  let offset = 0;

  return (
    <div className="card-surface p-4 flex flex-col justify-between">
      <div className="flex items-center justify-between mb-3">
        <span className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
          Decision Mix
        </span>
        <span className="font-mono-num text-[11px]" style={{ color: 'var(--text-muted)' }}>
          {total} claims
        </span>
      </div>
      {total === 0 ? (
        <div className="py-6 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
          No claims to visualize
        </div>
      ) : (
        <div className="flex items-center gap-4">
          <div className="relative h-24 w-24 shrink-0">
            <svg viewBox="0 0 100 100" className="h-full w-full -rotate-90">
              <circle
                cx="50"
                cy="50"
                r={radius}
                fill="none"
                stroke="var(--border-subtle)"
                strokeWidth={stroke}
              />
              {segments.map((seg) => {
                const dash = (seg.value / total) * circumference;
                const currentOffset = offset;
                offset += dash;
                return (
                  <circle
                    key={seg.key}
                    cx="50"
                    cy="50"
                    r={radius}
                    fill="none"
                    stroke={seg.color}
                    strokeWidth={stroke}
                    strokeDasharray={`${Math.max(dash - 1.2, 0.5)} ${circumference}`}
                    strokeDashoffset={-currentOffset}
                    strokeLinecap="butt"
                  >
                    <title>{`${seg.label}: ${seg.value} (${Math.round((seg.value / total) * 100)}%)`}</title>
                  </circle>
                );
              })}
            </svg>
            <div className="absolute inset-0 flex flex-col items-center justify-center">
              <span className="font-mono-num text-base font-bold leading-none" style={{ color: 'var(--text-primary)' }}>
                {total}
              </span>
              <span className="mt-0.5 text-[10px]" style={{ color: 'var(--text-muted)' }}>
                total
              </span>
            </div>
          </div>
          <div className="flex-1 space-y-1.5 min-w-0">
            {segments.map((seg) => {
              const pct = Math.round((seg.value / total) * 100);
              return (
                <div key={seg.key} className="flex items-center justify-between gap-2 text-xs">
                  <span className="flex items-center gap-1.5 truncate" style={{ color: 'var(--text-secondary)' }}>
                    <span className="h-2 w-2 shrink-0 rounded-full" style={{ backgroundColor: seg.color }} />
                    {seg.label}
                  </span>
                  <span className="font-mono-num text-[11px] shrink-0" style={{ color: 'var(--text-muted)' }}>
                    <strong style={{ color: 'var(--text-primary)' }}>{seg.value}</strong> ({pct}%)
                  </span>
                </div>
              );
            })}
          </div>
        </div>
      )}
    </div>
  );
}

/**
 * Pure CSS grouped bar chart comparing Billed vs Payable by Claim Type & Rule Version.
 */
export function FinancialExposureChart({ claims }) {
  const stats = useMemo(() => {
    let totalBilled = 0;
    let totalPayable = 0;
    const byType = {
      inpatient: { label: 'Inpatient', billed: 0, payable: 0, count: 0 },
      daycare: { label: 'Day-care', billed: 0, payable: 0, count: 0 },
    };
    for (const c of claims) {
      const b = Number(c.billed_amount || 0);
      const p = Number(c.payable_amount || 0);
      totalBilled += b;
      totalPayable += p;
      const t = String(c.claim_type || '').toLowerCase() === 'daycare' ? 'daycare' : 'inpatient';
      byType[t].billed += b;
      byType[t].payable += p;
      byType[t].count += 1;
    }
    const maxVal = Math.max(byType.inpatient.billed, byType.daycare.billed, 1);
    const totalDeducted = Math.max(totalBilled - totalPayable, 0);
    const payablePct = totalBilled > 0 ? (totalPayable / totalBilled) * 100 : 0;
    return { totalBilled, totalPayable, totalDeducted, payablePct, groups: [byType.inpatient, byType.daycare], maxVal };
  }, [claims]);

  return (
    <div className="card-surface p-4 flex flex-col justify-between">
      <div className="flex items-center justify-between mb-3">
        <span className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
          Billed vs Payable
        </span>
        <span className="font-mono-num text-[11px]" style={{ color: 'var(--success-text)' }}>
          {stats.payablePct.toFixed(1)}% payout ratio
        </span>
      </div>
      <div className="space-y-3">
        {stats.groups.map((g) => (
          <div key={g.label} className="space-y-1">
            <div className="flex items-center justify-between text-[11px]">
              <span className="font-medium" style={{ color: 'var(--text-secondary)' }}>
                {g.label}{' '}
                <span style={{ color: 'var(--text-faint)' }}>({g.count})</span>
              </span>
              <span className="font-mono-num" style={{ color: 'var(--text-muted)' }}>
                {fmtCompactInr(g.payable)} / {fmtCompactInr(g.billed)}
              </span>
            </div>
            <div className="relative h-2.5 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
              <div
                className="h-full rounded-full transition-all duration-500"
                style={{
                  width: `${Math.min(100, (g.billed / stats.maxVal) * 100)}%`,
                  backgroundColor: 'var(--danger-soft)',
                  border: '1px solid var(--danger-border)',
                }}
              />
              <div
                className="absolute inset-y-0 left-0 rounded-full transition-all duration-500"
                style={{
                  width: `${Math.min(100, (g.payable / stats.maxVal) * 100)}%`,
                  backgroundColor: g.label === 'Day-care' ? 'var(--accent)' : 'var(--success)',
                }}
              />
            </div>
          </div>
        ))}
      </div>
      <div className="mt-3 flex items-center justify-between border-t pt-2.5 text-[11px]" style={{ borderColor: 'var(--border-subtle)' }}>
        <span style={{ color: 'var(--text-muted)' }}>
          Deducted:{' '}
          <strong className="font-mono-num" style={{ color: 'var(--danger-text)' }}>
            {fmtCompactInr(stats.totalDeducted)}
          </strong>
        </span>
        <span style={{ color: 'var(--text-muted)' }}>
          Payable:{' '}
          <strong className="font-mono-num" style={{ color: 'var(--success-text)' }}>
            {fmtCompactInr(stats.totalPayable)}
          </strong>
        </span>
      </div>
    </div>
  );
}

/**
 * Pure CSS breakdown bar for queue composition (Network, Rule Version, Fraud Flagged).
 */
export function PortfolioSignalsChart({ claims }) {
  const data = useMemo(() => {
    const total = Math.max(claims.length, 1);
    let network = 0;
    let nonNetwork = 0;
    let unknownNet = 0;
    let v1 = 0;
    let v2 = 0;
    let fraud = 0;
    let failed = 0;
    for (const c of claims) {
      const eff = c.effective_network_hospital ?? c.network_hospital;
      if (eff === true) network += 1;
      else if (eff === false) nonNetwork += 1;
      else unknownNet += 1;

      if (String(c.rule_version || '').toLowerCase() === 'v2') v2 += 1;
      else v1 += 1;

      if (Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0) fraud += 1;
      if (c.status === 'failed') failed += 1;
    }
    return { total, rawTotal: claims.length, network, nonNetwork, unknownNet, v1, v2, fraud, failed };
  }, [claims]);

  return (
    <div className="card-surface p-4 flex flex-col justify-between">
      <div className="flex items-center justify-between mb-3">
        <span className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
          Portfolio Signals
        </span>
        <span className="font-mono-num text-[11px]" style={{ color: 'var(--text-muted)' }}>
          v1: {data.v1} · v2: {data.v2}
        </span>
      </div>
      <div className="space-y-3">
        <div>
          <div className="mb-1 flex justify-between text-[11px]">
            <span style={{ color: 'var(--text-secondary)' }}>Network Split</span>
            <span className="font-mono-num" style={{ color: 'var(--text-muted)' }}>
              {data.network} / {data.nonNetwork} / {data.unknownNet}?
            </span>
          </div>
          <div className="flex h-2.5 w-full overflow-hidden rounded-full gap-0.5" style={{ backgroundColor: 'var(--bg-elevated)' }}>
            {data.network > 0 && (
              <div
                title={`Network: ${data.network}`}
                style={{ width: `${(data.network / data.total) * 100}%`, backgroundColor: 'var(--success)' }}
              />
            )}
            {data.nonNetwork > 0 && (
              <div
                title={`Non-Network: ${data.nonNetwork}`}
                style={{ width: `${(data.nonNetwork / data.total) * 100}%`, backgroundColor: 'var(--danger)' }}
              />
            )}
            {data.unknownNet > 0 && (
              <div
                title={`Unknown: ${data.unknownNet}`}
                style={{ width: `${(data.unknownNet / data.total) * 100}%`, backgroundColor: 'var(--warning)' }}
              />
            )}
          </div>
        </div>
        <div>
          <div className="mb-1 flex justify-between text-[11px]">
            <span style={{ color: 'var(--text-secondary)' }}>Rule Routing</span>
            <span className="font-mono-num" style={{ color: 'var(--text-muted)' }}>
              {data.rawTotal > 0 ? Math.round((data.v2 / data.total) * 100) : 0}% on v2
            </span>
          </div>
          <div className="flex h-2.5 w-full overflow-hidden rounded-full gap-0.5" style={{ backgroundColor: 'var(--bg-elevated)' }}>
            {data.v1 > 0 && (
              <div
                title={`v1: ${data.v1}`}
                style={{ width: `${(data.v1 / data.total) * 100}%`, backgroundColor: 'var(--info)' }}
              />
            )}
            {data.v2 > 0 && (
              <div
                title={`v2: ${data.v2}`}
                style={{ width: `${(data.v2 / data.total) * 100}%`, backgroundColor: 'var(--accent)' }}
              />
            )}
          </div>
        </div>
        <div className="flex items-center justify-between border-t pt-2.5 text-[11px]" style={{ borderColor: 'var(--border-subtle)' }}>
          <span style={{ color: data.fraud > 0 ? 'var(--danger-text)' : 'var(--text-muted)' }}>
            Fraud flagged: <strong className="font-mono-num">{data.fraud}</strong>
          </span>
          <span style={{ color: data.failed > 0 ? 'var(--warning-text)' : 'var(--text-muted)' }}>
            Failed: <strong className="font-mono-num">{data.failed}</strong>
          </span>
        </div>
      </div>
    </div>
  );
}

/**
 * Pure CSS Payable vs Deducted breakdown bar for Claim Detail.
 */
export function PayableBreakdownBar({ billed, payable, deducted }) {
  const b = Number(billed || 0);
  const p = Math.max(0, Number(payable || 0));
  const d = Math.max(0, Number(deducted ?? Math.max(b - p, 0)));
  const denom = Math.max(b, p + d, 1);
  const payPct = Math.min(100, (p / denom) * 100);
  const dedPct = Math.min(100 - payPct, (d / denom) * 100);

  return (
    <div className="card-surface p-3.5">
      <div className="mb-2 flex items-center justify-between text-xs">
        <span className="font-semibold" style={{ color: 'var(--text-primary)' }}>
          Payable Breakdown
        </span>
        <div className="flex items-center gap-3 font-mono-num text-[11px]">
          <span style={{ color: 'var(--success-text)' }}>
            ● Payable {b > 0 ? `${payPct.toFixed(1)}%` : '0%'}
          </span>
          <span style={{ color: 'var(--danger-text)' }}>
            ● Deducted {b > 0 ? `${dedPct.toFixed(1)}%` : '0%'}
          </span>
        </div>
      </div>
      <div className="flex h-3 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
        <div
          className="h-full transition-all duration-500"
          style={{ width: `${payPct}%`, backgroundColor: 'var(--success)' }}
          title={`Payable: ${payPct.toFixed(1)}%`}
        />
        <div
          className="h-full transition-all duration-500"
          style={{ width: `${dedPct}%`, backgroundColor: 'var(--danger)' }}
          title={`Deducted: ${dedPct.toFixed(1)}%`}
        />
      </div>
    </div>
  );
}

/**
 * Pure CSS Category Spend mini bars on Claim Detail.
 */
export function CategorySpendBars({ lineItems }) {
  const categories = useMemo(() => {
    const map = new Map();
    for (const li of lineItems || []) {
      const cat = li.charge_category || 'other';
      const prev = map.get(cat) || { cat, billed: 0, payable: 0, deducted: 0 };
      prev.billed += Number(li.billed_amount || 0);
      prev.payable += Number(li.payable_amount || 0);
      prev.deducted += Number(li.deducted_amount || 0);
      map.set(cat, prev);
    }
    const arr = Array.from(map.values()).sort((a, b) => b.billed - a.billed);
    const maxBilled = Math.max(arr[0]?.billed || 0, 1);
    return { arr: arr.slice(0, 6), maxBilled };
  }, [lineItems]);

  if (categories.arr.length === 0) return null;

  return (
    <div className="card-surface p-3.5">
      <div className="mb-2.5 flex items-center justify-between">
        <span className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
          Spend by Category
        </span>
        <span className="text-[11px]" style={{ color: 'var(--text-muted)' }}>
          Payable (green) vs Deducted (red)
        </span>
      </div>
      <div className="space-y-2">
        {categories.arr.map((row) => (
          <div key={row.cat} className="grid grid-cols-[110px_1fr_76px] items-center gap-2 text-[11px]">
            <span className="truncate font-medium capitalize" style={{ color: 'var(--text-secondary)' }}>
              {row.cat.replace(/_/g, ' ')}
            </span>
            <div className="flex h-2 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
              <div
                style={{ width: `${(row.payable / categories.maxBilled) * 100}%`, backgroundColor: 'var(--success)' }}
              />
              <div
                style={{ width: `${(row.deducted / categories.maxBilled) * 100}%`, backgroundColor: 'var(--danger)' }}
              />
            </div>
            <span className="font-mono-num text-right" style={{ color: 'var(--text-muted)' }}>
              {fmtCompactInr(row.billed)}
            </span>
          </div>
        ))}
      </div>
    </div>
  );
}

/**
 * Pure SVG trend chart for Eval Runs (Decision Acc, Exact Match %, Field F1).
 */
export function EvalTrendChart({ runs }) {
  const ordered = useMemo(() => {
    return [...(runs || [])].reverse().slice(-12);
  }, [runs]);

  if (ordered.length === 0) return null;

  const w = 520;
  const h = 160;
  const padX = 36;
  const padY = 18;
  const plotW = w - padX * 2;
  const plotH = h - padY * 2;

  const toPct = (val, isFraction) => {
    if (val === null || val === undefined || Number.isNaN(Number(val))) return null;
    const n = Number(val);
    return isFraction && n <= 1.01 ? n * 100 : n;
  };

  const makePath = (getter) => {
    const pts = [];
    ordered.forEach((r, idx) => {
      const yVal = getter(r);
      if (yVal === null) return;
      const x = ordered.length === 1 ? padX + plotW / 2 : padX + (idx / (ordered.length - 1)) * plotW;
      const y = padY + plotH - (Math.max(0, Math.min(100, yVal)) / 100) * plotH;
      pts.push({ x, y, val: yVal, label: r.rule_version });
    });
    const d = pts.map((p, i) => `${i === 0 ? 'M' : 'L'} ${p.x.toFixed(1)} ${p.y.toFixed(1)}`).join(' ');
    return { d, pts };
  };

  const accLine = makePath((r) => toPct(r.decision_accuracy, true));
  const f1Line = makePath((r) => toPct(r.field_f1, true));
  const exactLine = makePath((r) => toPct(r.exact_match_pct, false));

  return (
    <div className="card-surface p-4">
      <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
        <span className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
          Eval Quality Trend (last {ordered.length} runs)
        </span>
        <div className="flex flex-wrap items-center gap-3 text-[11px]">
          <span style={{ color: 'var(--accent-text)' }}>● Decision Acc</span>
          <span style={{ color: 'var(--success-text)' }}>● Field F1</span>
          <span style={{ color: 'var(--warning-text)' }}>● Exact Match %</span>
        </div>
      </div>
      <div className="w-full overflow-x-auto">
        <svg viewBox={`0 0 ${w} ${h}`} className="w-full min-w-[320px] max-h-44">
          {[0, 25, 50, 75, 100].map((tick) => {
            const y = padY + plotH - (tick / 100) * plotH;
            return (
              <g key={tick}>
                <line
                  x1={padX}
                  x2={w - padX}
                  y1={y}
                  y2={y}
                  stroke="var(--border-subtle)"
                  strokeDasharray={tick === 0 ? undefined : '3 3'}
                />
                <text x={padX - 6} y={y + 3} textAnchor="end" fontSize="9" fill="var(--text-faint)">
                  {tick}%
                </text>
              </g>
            );
          })}

          {accLine.d && <path d={accLine.d} fill="none" stroke="var(--accent)" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />}
          {f1Line.d && <path d={f1Line.d} fill="none" stroke="var(--success)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />}
          {exactLine.d && <path d={exactLine.d} fill="none" stroke="var(--warning)" strokeWidth="2" strokeDasharray="4 3" strokeLinecap="round" strokeLinejoin="round" />}

          {accLine.pts.map((p, i) => (
            <circle key={`a-${i}`} cx={p.x} cy={p.y} r="3" fill="var(--accent)">
              <title>{`${p.label} Decision Acc: ${p.val.toFixed(1)}%`}</title>
            </circle>
          ))}
          {f1Line.pts.map((p, i) => (
            <circle key={`f-${i}`} cx={p.x} cy={p.y} r="2.8" fill="var(--success)">
              <title>{`${p.label} Field F1: ${p.val.toFixed(1)}%`}</title>
            </circle>
          ))}
          {exactLine.pts.map((p, i) => (
            <circle key={`e-${i}`} cx={p.x} cy={p.y} r="2.8" fill="var(--warning)">
              <title>{`${p.label} Exact Match: ${p.val.toFixed(1)}%`}</title>
            </circle>
          ))}
        </svg>
      </div>
    </div>
  );
}

/**
 * Pure CSS horizontal stage latency bar chart for selected eval run.
 */
export function StageLatencyChart({ timings }) {
  const entries = useMemo(() => {
    if (!timings || typeof timings !== 'object') return [];
    return Object.entries(timings)
      .map(([stage, ms]) => ({ stage, ms: Number(ms || 0) }))
      .sort((a, b) => b.ms - a.ms);
  }, [timings]);

  if (entries.length === 0) return null;
  const maxMs = Math.max(entries[0]?.ms || 0, 1);

  return (
    <div className="mt-3 space-y-2 border-t pt-3" style={{ borderColor: 'var(--border-subtle)' }}>
      {entries.map((row) => {
        const label = row.ms >= 1000 ? `${(row.ms / 1000).toFixed(2)}s` : `${Math.round(row.ms)}ms`;
        return (
          <div key={row.stage} className="grid grid-cols-[150px_1fr_64px] items-center gap-2 text-xs">
            <span className="truncate font-medium" style={{ color: 'var(--text-secondary)' }}>
              {row.stage}
            </span>
            <div className="h-2.5 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
              <div
                className="h-full rounded-full transition-all duration-500"
                style={{
                  width: `${Math.max(2, (row.ms / maxMs) * 100)}%`,
                  background: 'linear-gradient(90deg, var(--accent), var(--info))',
                }}
              />
            </div>
            <span className="font-mono-num text-right text-[11px]" style={{ color: 'var(--text-primary)' }}>
              {label}
            </span>
          </div>
        );
      })}
    </div>
  );
}
