import { useMemo } from 'react';

function fmtCompactInr(v) {
  const n = Number(v || 0);
  if (n >= 10000000) return `₹${(n / 10000000).toFixed(2)}Cr`;
  if (n >= 100000) return `₹${(n / 100000).toFixed(1)}L`;
  if (n >= 1000) return `₹${(n / 1000).toFixed(1)}k`;
  return `₹${Math.round(n)}`;
}

/**
 * Clean grouped bar chart showing Billed vs Payable split by Category/Type & Rule Version.
 */
export function ClaimsOverviewBarChart({ claims }) {
  const { rows, maxBilled, totalBilled, totalPayable, payoutPct } = useMemo(() => {
    const groups = [
      { key: 'inpatient', label: 'Inpatient', billed: 0, payable: 0, count: 0 },
      { key: 'daycare', label: 'Day-care', billed: 0, payable: 0, count: 0 },
      { key: 'v1', label: 'Rule v1', billed: 0, payable: 0, count: 0 },
      { key: 'v2', label: 'Rule v2', billed: 0, payable: 0, count: 0 },
      { key: 'network', label: 'Network', billed: 0, payable: 0, count: 0 },
      { key: 'nonnet', label: 'Non-Net', billed: 0, payable: 0, count: 0 },
    ];
    let bSum = 0;
    let pSum = 0;
    for (const c of claims) {
      const b = Number(c.billed_amount || 0);
      const p = Number(c.payable_amount || 0);
      bSum += b;
      pSum += p;
      const isDc = String(c.claim_type || '').toLowerCase() === 'daycare';
      const tIdx = isDc ? 1 : 0;
      groups[tIdx].billed += b;
      groups[tIdx].payable += p;
      groups[tIdx].count += 1;

      const isV2 = String(c.rule_version || '').toLowerCase() === 'v2';
      const rIdx = isV2 ? 3 : 2;
      groups[rIdx].billed += b;
      groups[rIdx].payable += p;
      groups[rIdx].count += 1;

      const eff = c.effective_network_hospital ?? c.network_hospital;
      if (eff === true) {
        groups[4].billed += b;
        groups[4].payable += p;
        groups[4].count += 1;
      } else if (eff === false) {
        groups[5].billed += b;
        groups[5].payable += p;
        groups[5].count += 1;
      }
    }
    const maxB = Math.max(...groups.map((g) => g.billed), 1);
    return {
      rows: groups,
      maxBilled: maxB,
      totalBilled: bSum,
      totalPayable: pSum,
      payoutPct: bSum > 0 ? (pSum / bSum) * 100 : 0,
    };
  }, [claims]);

  return (
    <div className="panel p-5 flex flex-col justify-between h-full">
      <div className="flex flex-wrap items-start justify-between gap-2 mb-5">
        <div>
          <h3 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
            Claims Exposure Overview
          </h3>
          <p className="text-xs mt-0.5" style={{ color: 'var(--text-muted)' }}>
            Billed vs Payable across claim type, rule version, and network status
          </p>
        </div>
        <div className="flex items-center gap-4 text-[11px]" style={{ color: 'var(--text-secondary)' }}>
          <span className="inline-flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-sm" style={{ backgroundColor: 'var(--border-strong)' }} />
            Billed
          </span>
          <span className="inline-flex items-center gap-1.5">
            <span className="h-2.5 w-2.5 rounded-sm" style={{ backgroundColor: 'var(--accent)' }} />
            Payable
          </span>
        </div>
      </div>

      {/* Vertical grouped columns */}
      <div className="grid grid-cols-6 gap-3 items-end h-40 pt-2 border-b" style={{ borderColor: 'var(--border-subtle)' }}>
        {rows.map((g) => {
          const bH = Math.max(g.billed > 0 ? 6 : 0, (g.billed / maxBilled) * 100);
          const pH = Math.max(g.payable > 0 ? 6 : 0, (g.payable / maxBilled) * 100);
          return (
            <div key={g.key} className="flex flex-col items-center h-full justify-end group">
              <div className="flex items-end justify-center gap-1.5 w-full h-full px-1">
                <div
                  title={`${g.label} Billed (${g.count}): ${fmtCompactInr(g.billed)}`}
                  className="w-3 sm:w-4 rounded-t-sm transition-all duration-300"
                  style={{ height: `${bH}%`, backgroundColor: 'var(--border-strong)' }}
                />
                <div
                  title={`${g.label} Payable (${g.count}): ${fmtCompactInr(g.payable)}`}
                  className="w-3 sm:w-4 rounded-t-sm transition-all duration-300"
                  style={{ height: `${pH}%`, backgroundColor: 'var(--accent)' }}
                />
              </div>
            </div>
          );
        })}
      </div>
      <div className="grid grid-cols-6 gap-3 pt-2 text-center">
        {rows.map((g) => (
          <div key={`${g.key}-lbl`}>
            <div className="text-[11px] font-medium truncate" style={{ color: 'var(--text-secondary)' }}>{g.label}</div>
            <div className="font-mono-num text-[10px]" style={{ color: 'var(--text-faint)' }}>{g.count}</div>
          </div>
        ))}
      </div>

      <div className="mt-4 pt-3 border-t flex flex-wrap items-center justify-between gap-2 text-xs" style={{ borderColor: 'var(--border-subtle)' }}>
        <div className="flex items-center gap-5">
          <div>
            <span style={{ color: 'var(--text-muted)' }}>Total Billed: </span>
            <strong className="font-mono-num" style={{ color: 'var(--text-primary)' }}>{fmtCompactInr(totalBilled)}</strong>
          </div>
          <div>
            <span style={{ color: 'var(--text-muted)' }}>Total Payable: </span>
            <strong className="font-mono-num" style={{ color: 'var(--success-text)' }}>{fmtCompactInr(totalPayable)}</strong>
          </div>
        </div>
        <span className="font-mono-num text-[11px] font-semibold" style={{ color: 'var(--accent-text)' }}>
          {payoutPct.toFixed(1)}% payout ratio
        </span>
      </div>
    </div>
  );
}

/**
 * Clean donut chart for decision distribution.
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
      { key: 'approve', label: 'Approved', value: counts.approve, color: 'var(--success)' },
      { key: 'partial', label: 'Partial', value: counts.partial, color: 'var(--warning)' },
      { key: 'query', label: 'Query', value: counts.query, color: 'var(--info)' },
      { key: 'reject', label: 'Rejected', value: counts.reject, color: 'var(--danger)' },
      { key: 'pending', label: 'Pending', value: counts.pending, color: 'var(--border-strong)' },
    ].filter((x) => x.value > 0);
    return { segments: items, total: items.reduce((acc, x) => acc + x.value, 0) };
  }, [claims]);

  const radius = 38;
  const stroke = 12;
  const circumference = 2 * Math.PI * radius;
  let offset = 0;

  return (
    <div className="panel p-5 flex flex-col justify-between h-full">
      <div className="flex items-start justify-between mb-4">
        <div>
          <h3 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
            Decision Breakdown
          </h3>
          <p className="text-xs mt-0.5" style={{ color: 'var(--text-muted)' }}>
            Current queue outcomes
          </p>
        </div>
        <span className="font-mono-num text-xs" style={{ color: 'var(--text-muted)' }}>
          {total} total
        </span>
      </div>

      {total === 0 ? (
        <div className="py-10 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
          No claims in view
        </div>
      ) : (
        <div className="flex flex-col items-center gap-4">
          <div className="relative h-32 w-32 shrink-0">
            <svg viewBox="0 0 100 100" className="h-full w-full -rotate-90">
              <circle cx="50" cy="50" r={radius} fill="none" stroke="var(--bg-elevated)" strokeWidth={stroke} />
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
                    strokeDasharray={`${Math.max(dash - 1, 0.5)} ${circumference}`}
                    strokeDashoffset={-currentOffset}
                  >
                    <title>{`${seg.label}: ${seg.value} (${Math.round((seg.value / total) * 100)}%)`}</title>
                  </circle>
                );
              })}
            </svg>
            <div className="absolute inset-0 flex flex-col items-center justify-center">
              <span className="font-mono-num text-xl font-bold leading-none" style={{ color: 'var(--text-primary)' }}>
                {total}
              </span>
              <span className="mt-1 text-[10px]" style={{ color: 'var(--text-muted)' }}>
                claims
              </span>
            </div>
          </div>

          <div className="w-full space-y-1.5">
            {segments.map((seg) => {
              const pct = Math.round((seg.value / total) * 100);
              return (
                <div key={seg.key} className="flex items-center justify-between text-xs">
                  <span className="flex items-center gap-2" style={{ color: 'var(--text-secondary)' }}>
                    <span className="h-2 w-2 rounded-full" style={{ backgroundColor: seg.color }} />
                    {seg.label}
                  </span>
                  <span className="font-mono-num text-[11px]" style={{ color: 'var(--text-muted)' }}>
                    <strong style={{ color: 'var(--text-primary)' }}>{seg.value}</strong> · {pct}%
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
    <div className="panel p-4">
      <div className="mb-2 flex items-center justify-between text-xs">
        <span className="font-semibold" style={{ color: 'var(--text-primary)' }}>
          Payable Breakdown
        </span>
        <div className="flex items-center gap-3 font-mono-num text-[11px]">
          <span style={{ color: 'var(--success-text)' }}>Payable {b > 0 ? `${payPct.toFixed(1)}%` : '0%'}</span>
          <span style={{ color: 'var(--danger-text)' }}>Deducted {b > 0 ? `${dedPct.toFixed(1)}%` : '0%'}</span>
        </div>
      </div>
      <div className="flex h-2.5 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
        <div style={{ width: `${payPct}%`, backgroundColor: 'var(--success)' }} />
        <div style={{ width: `${dedPct}%`, backgroundColor: 'var(--danger)' }} />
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
    <div className="panel p-4">
      <div className="mb-3 flex items-center justify-between">
        <span className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
          Spend by Category
        </span>
        <span className="text-[11px]" style={{ color: 'var(--text-muted)' }}>
          Payable vs Deducted
        </span>
      </div>
      <div className="space-y-2.5">
        {categories.arr.map((row) => (
          <div key={row.cat} className="grid grid-cols-[110px_1fr_72px] items-center gap-2 text-[11px]">
            <span className="truncate font-medium capitalize" style={{ color: 'var(--text-secondary)' }}>
              {row.cat.replace(/_/g, ' ')}
            </span>
            <div className="flex h-2 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
              <div style={{ width: `${(row.payable / categories.maxBilled) * 100}%`, backgroundColor: 'var(--success)' }} />
              <div style={{ width: `${(row.deducted / categories.maxBilled) * 100}%`, backgroundColor: 'var(--danger)' }} />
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
 * Pure SVG trend chart for Eval Runs.
 */
export function EvalTrendChart({ runs }) {
  const ordered = useMemo(() => [...(runs || [])].reverse().slice(-12), [runs]);
  if (ordered.length === 0) return null;

  const w = 520;
  const h = 155;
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
    <div className="panel p-5">
      <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
        <span className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
          Eval Quality Trend
        </span>
        <div className="flex flex-wrap items-center gap-4 text-[11px]" style={{ color: 'var(--text-secondary)' }}>
          <span className="inline-flex items-center gap-1.5"><span className="h-2 w-2 rounded-full" style={{ backgroundColor: 'var(--accent)' }} />Decision Acc</span>
          <span className="inline-flex items-center gap-1.5"><span className="h-2 w-2 rounded-full" style={{ backgroundColor: 'var(--success)' }} />Field F1</span>
          <span className="inline-flex items-center gap-1.5"><span className="h-2 w-2 rounded-full" style={{ backgroundColor: 'var(--warning)' }} />Exact Match %</span>
        </div>
      </div>
      <div className="w-full overflow-x-auto">
        <svg viewBox={`0 0 ${w} ${h}`} className="w-full min-w-[320px] max-h-44">
          {[0, 25, 50, 75, 100].map((tick) => {
            const y = padY + plotH - (tick / 100) * plotH;
            return (
              <g key={tick}>
                <line x1={padX} x2={w - padX} y1={y} y2={y} stroke="var(--border-subtle)" strokeDasharray={tick === 0 ? undefined : '3 3'} />
                <text x={padX - 6} y={y + 3} textAnchor="end" fontSize="9" fill="var(--text-faint)">
                  {tick}%
                </text>
              </g>
            );
          })}
          {accLine.d && <path d={accLine.d} fill="none" stroke="var(--accent)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />}
          {f1Line.d && <path d={f1Line.d} fill="none" stroke="var(--success)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />}
          {exactLine.d && <path d={exactLine.d} fill="none" stroke="var(--warning)" strokeWidth="2" strokeDasharray="4 3" strokeLinecap="round" strokeLinejoin="round" />}
          {accLine.pts.map((p, i) => (
            <circle key={`a-${i}`} cx={p.x} cy={p.y} r="3" fill="var(--accent)"><title>{`${p.label} Decision Acc: ${p.val.toFixed(1)}%`}</title></circle>
          ))}
          {f1Line.pts.map((p, i) => (
            <circle key={`f-${i}`} cx={p.x} cy={p.y} r="2.8" fill="var(--success)"><title>{`${p.label} Field F1: ${p.val.toFixed(1)}%`}</title></circle>
          ))}
          {exactLine.pts.map((p, i) => (
            <circle key={`e-${i}`} cx={p.x} cy={p.y} r="2.8" fill="var(--warning)"><title>{`${p.label} Exact Match: ${p.val.toFixed(1)}%`}</title></circle>
          ))}
        </svg>
      </div>
    </div>
  );
}

/**
 * Pure CSS horizontal stage latency bars.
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
    <div className="mt-4 space-y-2.5 border-t pt-4" style={{ borderColor: 'var(--border-subtle)' }}>
      {entries.map((row) => {
        const label = row.ms >= 1000 ? `${(row.ms / 1000).toFixed(2)}s` : `${Math.round(row.ms)}ms`;
        return (
          <div key={row.stage} className="grid grid-cols-[150px_1fr_64px] items-center gap-3 text-xs">
            <span className="truncate font-medium" style={{ color: 'var(--text-secondary)' }}>{row.stage}</span>
            <div className="h-2 w-full overflow-hidden rounded-full" style={{ backgroundColor: 'var(--bg-elevated)' }}>
              <div className="h-full rounded-full" style={{ width: `${Math.max(2, (row.ms / maxMs) * 100)}%`, backgroundColor: 'var(--accent)' }} />
            </div>
            <span className="font-mono-num text-right text-[11px]" style={{ color: 'var(--text-primary)' }}>{label}</span>
          </div>
        );
      })}
    </div>
  );
}
