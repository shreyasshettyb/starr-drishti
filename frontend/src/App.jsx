import { Fragment, useEffect, useMemo, useRef, useState, useCallback } from 'react';
import {
  askClaimCopilot,
  clearAuth,
  fetchDocumentBlob,
  getClaimDetail,
  getStoredUser,
  getToken,
  getTurnaroundMetrics,
  listClaims,
  listEvalRuns,
  login,
  readjudicateClaim,
  reconcileSoapSync,
  retrySoapSync,
  runEval,
  submitDecision,
  updateClaimNetwork,
  uploadClaim,
} from './api.js';
import { InfoTooltip, TOOLTIP_CONTENT } from './components/InfoTooltip.jsx';
import {
  CategorySpendBars,
  ClaimsOverviewBarChart,
  DecisionDonutChart,
  EvalTrendChart,
  PayableBreakdownBar,
  StageLatencyChart,
} from './components/MiniCharts.jsx';
import starrHealthSvg from './components/Starr Health.svg?raw';

const THEME_KEY = 'starr_theme';

function getInitialTheme() {
  try {
    const saved = localStorage.getItem(THEME_KEY);
    return saved === 'light' || saved === 'dark' ? saved : 'light';
  } catch {
    return 'light';
  }
}

function getGreeting() {
  const hr = new Date().getHours();
  if (hr < 12) return 'Good morning';
  if (hr < 17) return 'Good afternoon';
  return 'Good evening';
}

function getInitials(name) {
  const parts = String(name || 'O').trim().split(/\s+/);
  if (parts.length >= 2) return (parts[0][0] + parts[1][0]).toUpperCase();
  return parts[0].slice(0, 2).toUpperCase();
}

function Badge({ children, tone = 'slate', dot = false }) {
  const toneStyles = {
    slate: { bg: 'var(--slate-soft)', color: 'var(--slate-text)', border: 'var(--slate-border)', dot: 'var(--text-faint)' },
    green: { bg: 'var(--success-soft)', color: 'var(--success-text)', border: 'var(--success-border)', dot: 'var(--success)' },
    amber: { bg: 'var(--warning-soft)', color: 'var(--warning-text)', border: 'var(--warning-border)', dot: 'var(--warning)' },
    red: { bg: 'var(--danger-soft)', color: 'var(--danger-text)', border: 'var(--danger-border)', dot: 'var(--danger)' },
    blue: { bg: 'var(--info-soft)', color: 'var(--info-text)', border: 'var(--info-border)', dot: 'var(--info)' },
    teal: { bg: 'var(--accent-soft)', color: 'var(--accent-text)', border: 'var(--accent-border)', dot: 'var(--accent)' },
    violet: { bg: 'var(--violet-soft)', color: 'var(--violet-text)', border: 'var(--violet-border)', dot: 'var(--violet-text)' },
  };
  const s = toneStyles[tone] || toneStyles.slate;
  return (
    <span
      className="inline-flex items-center gap-1.5 rounded-md border px-2 py-0.5 text-[11px] font-medium leading-tight whitespace-nowrap"
      style={{ backgroundColor: s.bg, color: s.color, borderColor: s.border }}
    >
      {dot && <span className="h-1.5 w-1.5 shrink-0 rounded-full" style={{ backgroundColor: s.dot }} />}
      {children}
    </span>
  );
}

function BrandMark({ className = 'h-10' }) {
  return (
    <div
      className={`inline-flex shrink-0 items-center [&>svg]:h-full [&>svg]:w-auto ${className}`}
      dangerouslySetInnerHTML={{ __html: starrHealthSvg }}
    />
  );
}

function CopyButton({ value, label = 'Copy' }) {
  const [copied, setCopied] = useState(false);
  if (!value) return null;
  async function handleCopy(e) {
    e.stopPropagation();
    try {
      await navigator.clipboard.writeText(String(value));
      setCopied(true);
      setTimeout(() => setCopied(false), 1400);
    } catch {
      // ignore
    }
  }
  return (
    <button
      type="button"
      onClick={handleCopy}
      title={copied ? 'Copied!' : `${label}: ${value}`}
      aria-label={`${label} ${value}`}
      className="inline-flex h-5 w-5 shrink-0 items-center justify-center rounded opacity-45 hover:opacity-100 cursor-pointer"
      style={{ color: copied ? 'var(--success-text)' : 'var(--text-muted)' }}
    >
      {copied ? (
        <svg viewBox="0 0 16 16" className="h-3 w-3" fill="none" stroke="currentColor" strokeWidth="2.2">
          <path d="M3.5 8.5L6.5 11.5L12.5 4.5" strokeLinecap="round" strokeLinejoin="round" />
        </svg>
      ) : (
        <svg viewBox="0 0 16 16" className="h-3 w-3" fill="none" stroke="currentColor" strokeWidth="1.5">
          <rect x="5.5" y="5.5" width="7" height="7" rx="1.5" />
          <path d="M10.5 5.5V4A1.5 1.5 0 0 0 9 2.5H4A1.5 1.5 0 0 0 2.5 4V9A1.5 1.5 0 0 0 4 10.5H5.5" />
        </svg>
      )}
    </button>
  );
}

function SortIcon({ active, dir }) {
  if (!active || !dir) {
    return <span className="ml-1 text-[8px] opacity-35" aria-hidden="true">▲▼</span>;
  }
  return (
    <span className="ml-1 text-[9px]" style={{ color: 'var(--accent-text)' }} aria-hidden="true">
      {dir === 'asc' ? '▲' : '▼'}
    </span>
  );
}

function SortableTh({ label, sortKey, sortState, onSort, align = 'left', tooltip }) {
  const active = sortState.key === sortKey && sortState.dir !== 'none';
  return (
    <th
      className={`px-4 py-2.5 select-none whitespace-nowrap ${align === 'right' ? 'text-right' : align === 'center' ? 'text-center' : 'text-left'}`}
      style={{ color: active ? 'var(--text-primary)' : 'var(--text-muted)' }}
    >
      <span className={`inline-flex items-center gap-0.5 ${align === 'right' ? 'justify-end' : ''}`}>
        <button
          type="button"
          onClick={() => onSort(sortKey)}
          className="inline-flex items-center text-[11px] font-medium cursor-pointer hover:opacity-100"
        >
          <span>{label}</span>
          <SortIcon active={active} dir={sortState.dir} />
        </button>
        {tooltip && <InfoTooltip {...tooltip} />}
      </span>
    </th>
  );
}

function useTableSort(defaultKey = '', defaultDir = 'none') {
  const [sortState, setSortState] = useState({ key: defaultKey, dir: defaultDir });
  const toggleSort = useCallback((key) => {
    setSortState((prev) => {
      if (prev.key !== key) return { key, dir: 'asc' };
      if (prev.dir === 'asc') return { key, dir: 'desc' };
      if (prev.dir === 'desc') return { key: '', dir: 'none' };
      return { key, dir: 'asc' };
    });
  }, []);
  return { sortState, toggleSort };
}

function claimTypeLabel(t) {
  return String(t || '').toLowerCase() === 'daycare' ? 'Day-care' : 'Inpatient';
}

function decisionTone(d) {
  if (d === 'approve') return 'green';
  if (d === 'partial') return 'amber';
  if (d === 'query') return 'blue';
  if (d === 'reject') return 'red';
  return 'slate';
}

function networkLabel(claim) {
  const eff = claim.effective_network_hospital ?? claim.network_hospital;
  if (eff === true) return 'Network';
  if (eff === false) return 'Non-Network';
  return 'Unknown';
}

function networkTone(label) {
  if (label === 'Network') return 'green';
  if (label === 'Non-Network') return 'red';
  return 'amber';
}

function fmtMoney(v) {
  if (v === null || v === undefined) return '—';
  return new Intl.NumberFormat('en-IN', { style: 'currency', currency: 'INR', maximumFractionDigits: 2 }).format(v);
}

function fmtInrCost(v) {
  if (v === null || v === undefined || Number.isNaN(Number(v))) return '—';
  return `₹${Number(v).toFixed(4)}`;
}

function fmtMs(ms) {
  if (ms === null || ms === undefined || Number.isNaN(Number(ms))) return '—';
  const n = Number(ms);
  if (n >= 1000) return `${(n / 1000).toFixed(1)}s`;
  return `${Math.round(n)}ms`;
}

function ThemeToggle({ theme, onToggle }) {
  const isDark = theme === 'dark';
  return (
    <button
      type="button"
      onClick={onToggle}
      title={`Switch to ${isDark ? 'Light' : 'Dark'} mode`}
      aria-label={`Switch to ${isDark ? 'Light' : 'Dark'} mode`}
      className="btn-secondary inline-flex h-8 items-center gap-1.5 px-2.5 text-xs"
    >
      {isDark ? (
        <svg viewBox="0 0 20 20" className="h-3.5 w-3.5" fill="currentColor" style={{ color: 'var(--warning-text)' }}>
          <path d="M10 3a1 1 0 0 1 1 1v1a1 1 0 1 1-2 0V4a1 1 0 0 1 1-1Zm4.95 2.05a1 1 0 0 1 0 1.414l-.707.707a1 1 0 0 1-1.414-1.414l.707-.707a1 1 0 0 1 1.414 0ZM17 10a1 1 0 0 1-1 1h-1a1 1 0 1 1 0-2h1a1 1 0 0 1 1 1Zm-2.05 4.95a1 1 0 0 1-1.414 0l-.707-.707a1 1 0 1 1 1.414-1.414l.707.707a1 1 0 0 1 0 1.414ZM10 15a1 1 0 0 1 1 1v1a1 1 0 1 1-2 0v-1a1 1 0 0 1 1-1Zm-4.95-.05a1 1 0 0 1 0-1.414l.707-.707a1 1 0 0 1 1.414 1.414l-.707.707a1 1 0 0 1-1.414 0ZM5 10a1 1 0 0 1-1 1H3a1 1 0 1 1 0-2h1a1 1 0 0 1 1 1Zm.05-4.95a1 1 0 0 1 1.414 0l.707.707a1 1 0 1 1-1.414 1.414l-.707-.707a1 1 0 0 1 0-1.414ZM10 6.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 0 0 0-7Z" />
        </svg>
      ) : (
        <svg viewBox="0 0 20 20" className="h-3.5 w-3.5" fill="currentColor" style={{ color: 'var(--text-secondary)' }}>
          <path d="M17.293 13.293A8 8 0 0 1 6.707 2.707a8.001 8.001 0 1 0 10.586 10.586Z" />
        </svg>
      )}
      <span className="hidden sm:inline">{isDark ? 'Light' : 'Dark'}</span>
    </button>
  );
}

function TableSkeleton({ rows = 6, cols = 8 }) {
  return (
    <>
      {Array.from({ length: rows }).map((_, rIdx) => (
        <tr key={`skel-${rIdx}`} style={{ borderBottom: '1px solid var(--border-subtle)' }}>
          {Array.from({ length: cols }).map((__, cIdx) => (
            <td key={`skel-${rIdx}-${cIdx}`} className="px-4 py-3.5">
              <div className="skeleton-shimmer h-3.5" style={{ width: `${55 + ((rIdx * 13 + cIdx * 17) % 38)}%` }} />
            </td>
          ))}
        </tr>
      ))}
    </>
  );
}

function LoginScreen({ onLoggedIn, theme, onToggleTheme }) {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  async function handleSubmit(e) {
    e.preventDefault();
    setError('');
    setBusy(true);
    try {
      const { user } = await login(email, password);
      onLoggedIn(user);
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="hero-login-bg relative flex min-h-screen items-center justify-center p-4">
      <div className="absolute right-5 top-5">
        <ThemeToggle theme={theme} onToggle={onToggleTheme} />
      </div>
      <div className="panel w-full max-w-sm p-7">
        <div className="flex flex-col items-start gap-1">
          <BrandMark className="h-12" />
          <p className="text-xs font-medium" style={{ color: 'var(--text-muted)' }}>
            StarrDrishti · Health Claims Admin Panel
          </p>
        </div>
        <p className="mt-4 text-xs leading-relaxed" style={{ color: 'var(--text-muted)' }}>
          Sign in to review extracted hospital bills, verify policy deductions, and manage claim payouts.
        </p>
        <form onSubmit={handleSubmit} className="mt-5 space-y-4">
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Email</label>
            <input
              type="email"
              required
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              className="field-input mt-1 w-full px-3 py-2 text-sm"
              placeholder="officer@starrhealth.in"
            />
          </div>
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Password</label>
            <input
              type="password"
              required
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              className="field-input mt-1 w-full px-3 py-2 text-sm"
              placeholder="Enter password"
            />
          </div>
          <p className="text-xs" style={{ color: 'var(--text-muted)' }}>
            Demo Officer Email:<span className="font-mono-num">officer@starrhealth.in</span>, Password: <span className="font-mono-num">0zKmpffRSw4a7</span>
          </p>
          {error && (
            <p
              className="rounded-lg border px-3 py-2 text-xs"
              style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}
            >
              {error}
            </p>
          )}
          <button type="submit" disabled={busy} className="btn-primary w-full px-4 py-2 text-sm">
            {busy ? 'Signing in…' : 'Sign in'}
          </button>
        </form>
      </div>
    </div>
  );
}

function UploadClaimModal({ onClose, onUploaded }) {
  const [policyNumber, setPolicyNumber] = useState('');
  const [externalClaimId, setExternalClaimId] = useState('');
  const [claimType, setClaimType] = useState('inpatient');
  const [networkHospital, setNetworkHospital] = useState(true);
  const [files, setFiles] = useState([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  async function handleSubmit(e) {
    e.preventDefault();
    if (!files.length) {
      setError('Please select at least one PDF/JPG/PNG file.');
      return;
    }
    const allowedExt = /\.(pdf|jpe?g|png)$/i;
    const maxBytes = 25 * 1024 * 1024;
    for (const f of files) {
      if (!allowedExt.test(f.name || '')) {
        setError(`Unsupported file "${f.name}". Only PDF, JPG, and PNG files are allowed.`);
        return;
      }
      if (!f.size || f.size <= 0) {
        setError(`File "${f.name}" is empty (0 bytes) and cannot be uploaded.`);
        return;
      }
      if (f.size > maxBytes) {
        setError(`File "${f.name}" exceeds the 25 MB upload limit.`);
        return;
      }
    }
    setError('');
    setBusy(true);
    try {
      const fd = new FormData();
      fd.append('policy_number', policyNumber);
      if (externalClaimId.trim()) fd.append('external_claim_id', externalClaimId.trim());
      fd.append('claim_type', claimType);
      fd.append('network_hospital', networkHospital ? 'true' : 'false');
      for (const f of files) fd.append('files', f);
      await uploadClaim(fd);
      onUploaded();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/45 p-4">
      <div className="panel w-full max-w-md p-6">
        <div className="mb-4 flex items-center justify-between">
          <div>
            <h3 className="text-base font-semibold" style={{ color: 'var(--text-primary)' }}>Upload New Claim</h3>
            <p className="text-xs" style={{ color: 'var(--text-muted)' }}>Attach PDF, JPG, or PNG bills for adjudication.</p>
          </div>
          <button onClick={onClose} aria-label="Close modal" className="text-sm px-2 py-1 cursor-pointer" style={{ color: 'var(--text-muted)' }}>✕</button>
        </div>
        <form onSubmit={handleSubmit} className="space-y-3.5 text-sm">
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Policy Number *</label>
            <input
              required
              value={policyNumber}
              onChange={(e) => setPolicyNumber(e.target.value)}
              placeholder="POL-001"
              className="field-input font-mono-num mt-1 w-full px-3 py-2 text-sm"
            />
          </div>
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>External Claim ID (optional)</label>
            <input
              value={externalClaimId}
              onChange={(e) => setExternalClaimId(e.target.value)}
              placeholder="Auto-generated if blank"
              className="field-input font-mono-num mt-1 w-full px-3 py-2 text-sm"
            />
          </div>
          <div className="grid grid-cols-2 gap-3">
            <div>
              <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Claim Type</label>
              <select
                value={claimType}
                onChange={(e) => setClaimType(e.target.value)}
                className="field-input mt-1 w-full px-3 py-2 text-sm"
              >
                <option value="inpatient">Inpatient</option>
                <option value="daycare">Daycare</option>
              </select>
            </div>
            <div className="flex items-end pb-2">
              <label className="flex items-center gap-2 text-xs cursor-pointer" style={{ color: 'var(--text-secondary)' }}>
                <input type="checkbox" checked={networkHospital} onChange={(e) => setNetworkHospital(e.target.checked)} />
                Network hospital
              </label>
            </div>
          </div>
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Documents *</label>
            <label className="mt-1 inline-flex cursor-pointer items-center justify-center rounded-lg bg-gradient-to-r from-purple-600 via-violet-600 to-indigo-600 px-4 py-2 text-xs font-medium text-white shadow-sm transition hover:from-purple-700 hover:via-violet-700 hover:to-indigo-700 focus-within:ring-2 focus-within:ring-purple-500 focus-within:ring-offset-2">
              <span>Choose files</span>
              <input
                type="file"
                multiple
                accept=".pdf,.jpg,.jpeg,.png"
                onChange={(e) => setFiles(Array.from(e.target.files || []))}
                className="sr-only"
              />
            </label>
            {files.length > 0 && (
              <span className="ml-2 text-xs text-gray-600">
                {files.length} {files.length === 1 ? "file" : "files"} selected
              </span>
            )}
          </div>
          {error && (
            <div className="rounded-lg border px-3 py-2 text-xs" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
              {error}
            </div>
          )}
          <div className="flex justify-end gap-2 pt-2">
            <button type="button" onClick={onClose} className="btn-secondary px-3.5 py-1.5 text-sm">Cancel</button>
            <button type="submit" disabled={busy} className="btn-primary px-4 py-1.5 text-sm">
              {busy ? 'Uploading…' : 'Submit Claim'}
            </button>
          </div>
        </form>
      </div>
    </div>
  );
}

function EvalsView() {
  const [runs, setRuns] = useState([]);
  const [selectedRunId, setSelectedRunId] = useState(null);
  const [dataset, setDataset] = useState('gold_set_20');
  const [ruleMode, setRuleMode] = useState('auto');
  const [notes, setNotes] = useState('');
  const [busy, setBusy] = useState(false);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [msg, setMsg] = useState('');

  const [runRuleFilter, setRunRuleFilter] = useState('');
  const [passFailFilter, setPassFailFilter] = useState('all');
  const { sortState: evalSort, toggleSort: toggleEvalSort } = useTableSort('abs_error', 'desc');

  const loadRuns = useCallback(async () => {
    setError('');
    setLoading(true);
    try {
      const data = await listEvalRuns(20);
      const list = Array.isArray(data) ? data : data.runs || [];
      setRuns(list);
      if (list.length > 0) {
        setSelectedRunId((prev) => (prev && list.some((r) => r.id === prev) ? prev : list[0].id));
      }
    } catch (err) {
      setError(err.message);
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => { loadRuns(); }, [loadRuns]);

  async function triggerEval(persist) {
    setBusy(true);
    setError('');
    setMsg('');
    try {
      const result = await runEval({
        dataset,
        forceRuleVersion: ruleMode === 'auto' ? 'auto' : ruleMode,
        notes: notes.trim() || undefined,
        persist,
      });
      setNotes('');
      if (result?.id) setSelectedRunId(result.id);
      setMsg(persist ? 'Evaluation completed and claim updates persisted.' : 'Dry-run evaluation completed.');
      await loadRuns();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  const ruleVersionOptions = useMemo(() => {
    const s = new Set();
    for (const r of runs) if (r.rule_version) s.add(r.rule_version);
    return Array.from(s).sort();
  }, [runs]);

  const filteredRuns = useMemo(() => (runRuleFilter ? runs.filter((r) => r.rule_version === runRuleFilter) : runs), [runs, runRuleFilter]);
  const selectedRun = filteredRuns.find((r) => r.id === selectedRunId) || filteredRuns[0] || runs.find((r) => r.id === selectedRunId) || runs[0] || null;

  const filteredPerClaimResults = useMemo(() => {
    const raw = Array.isArray(selectedRun?.per_claim_results) ? selectedRun.per_claim_results : [];
    const filtered = raw.filter((c) => {
      if (passFailFilter === 'pass') return Boolean(c.exact_match);
      if (passFailFilter === 'fail') return !c.exact_match;
      return true;
    });
    if (!evalSort.key || evalSort.dir === 'none') return filtered;
    const mult = evalSort.dir === 'asc' ? 1 : -1;
    return [...filtered].sort((a, b) => {
      if (evalSort.key === 'claim_id') return String(a.claim_id || '').localeCompare(String(b.claim_id || '')) * mult;
      return (Number(a[evalSort.key] ?? -Infinity) - Number(b[evalSort.key] ?? -Infinity)) * mult;
    });
  }, [selectedRun, passFailFilter, evalSort]);

  return (
    <div className="space-y-5">
      <form onSubmit={(e) => { e.preventDefault(); triggerEval(false); }} className="panel flex flex-wrap items-end gap-3 p-4">
        <div>
          <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Dataset</label>
          <select value={dataset} onChange={(e) => setDataset(e.target.value)} className="field-input mt-1 w-40 px-3 py-1.5 text-sm">
            <option value="gold_set_20">gold_set_20</option>
            <option value="m7_eval_set">m7_eval_set</option>
          </select>
        </div>
        <div>
          <label className="flex items-center text-xs font-medium" style={{ color: 'var(--text-muted)' }}>
            Rule Mode <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} />
          </label>
          <select value={ruleMode} onChange={(e) => setRuleMode(e.target.value)} className="field-input mt-1 w-52 px-3 py-1.5 text-sm">
            <option value="auto">Auto (date-routed)</option>
            <option value="v1">Force v1 (Before baseline)</option>
          </select>
        </div>
        <div className="min-w-[200px] flex-1">
          <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Notes</label>
          <input value={notes} onChange={(e) => setNotes(e.target.value)} placeholder="Optional run notes..." className="field-input mt-1 w-full px-3 py-1.5 text-sm" />
        </div>
        <button type="submit" disabled={busy} className="btn-outline-accent px-4 py-1.5 text-sm">{busy ? 'Running…' : 'Dry-Run Eval'}</button>
        <button type="button" disabled={busy} onClick={() => triggerEval(true)} className="btn-primary px-4 py-1.5 text-sm">{busy ? 'Running…' : 'Run & Persist'}</button>
        <button type="button" onClick={loadRuns} className="btn-secondary px-3 py-1.5 text-sm">Refresh</button>
      </form>

      {error && <div className="rounded-lg border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>{error}</div>}
      {msg && <div className="rounded-lg border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--success-soft)', borderColor: 'var(--success-border)', color: 'var(--success-text)' }}>{msg}</div>}

      <EvalTrendChart runs={runs} />

      <div className="panel overflow-hidden">
        <div className="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-3" style={{ borderColor: 'var(--border-subtle)' }}>
          <h3 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
            Evaluation Runs ({filteredRuns.length})
          </h3>
          <select value={runRuleFilter} onChange={(e) => setRunRuleFilter(e.target.value)} className="field-input px-2.5 py-1 text-xs">
            <option value="">All rule versions</option>
            {ruleVersionOptions.map((rv) => <option key={rv} value={rv}>{rv}</option>)}
          </select>
        </div>
        <div className="overflow-x-auto">
          <table className="min-w-full text-sm">
            <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
              <tr className="text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>
                <th className="px-4 py-2.5"><span className="inline-flex items-center">Rule <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} /></span></th>
                <th className="px-4 py-2.5">Model</th>
                <th className="px-4 py-2.5 text-right">Claims</th>
                <th className="px-4 py-2.5 text-right"><span className="inline-flex items-center">Field F1 <InfoTooltip {...TOOLTIP_CONTENT.fieldF1} /></span></th>
                <th className="px-4 py-2.5 text-right"><span className="inline-flex items-center">Payable MAE <InfoTooltip {...TOOLTIP_CONTENT.payableMae} /></span></th>
                <th className="px-4 py-2.5 text-right"><span className="inline-flex items-center">Exact % <InfoTooltip {...TOOLTIP_CONTENT.exactMatch} /></span></th>
                <th className="px-4 py-2.5 text-right"><span className="inline-flex items-center">Decision Acc <InfoTooltip {...TOOLTIP_CONTENT.decisionAccuracy} /></span></th>
                <th className="px-4 py-2.5 text-right"><span className="inline-flex items-center">Avg ₹/Claim <InfoTooltip {...TOOLTIP_CONTENT.evalCost} /></span></th>
                <th className="px-4 py-2.5">Created</th>
              </tr>
            </thead>
            <tbody>
              {loading && runs.length === 0 ? (
                <TableSkeleton rows={3} cols={9} />
              ) : filteredRuns.length === 0 ? (
                <tr><td colSpan={9} className="px-4 py-8 text-center text-xs" style={{ color: 'var(--text-muted)' }}>No eval runs found.</td></tr>
              ) : (
                filteredRuns.map((r) => (
                  <tr
                    key={r.id || r.created_at}
                    onClick={() => setSelectedRunId(r.id)}
                    className="cursor-pointer"
                    style={{
                      borderBottom: '1px solid var(--border-subtle)',
                      backgroundColor: selectedRun?.id === r.id ? 'var(--accent-soft)' : 'transparent',
                    }}
                  >
                    <td className="px-4 py-2.5"><Badge tone={String(r.rule_version || '').includes('v2') ? 'violet' : 'blue'}>{r.rule_version}</Badge></td>
                    <td className="font-mono-num px-4 py-2.5 text-xs" style={{ color: 'var(--text-secondary)' }}>{r.model_name || '—'}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{r.claim_count ?? '—'}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{r.field_f1 ?? '—'}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{fmtMoney(r.payable_mae)}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: 'var(--warning-text)' }}>{r.exact_match_pct != null ? `${r.exact_match_pct}%` : '—'}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right font-semibold" style={{ color: 'var(--success-text)' }}>{r.decision_accuracy ?? '—'}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{fmtInrCost(r.avg_cost_inr)}</td>
                    <td className="px-4 py-2.5 text-xs" style={{ color: 'var(--text-muted)' }}>{r.created_at ? new Date(r.created_at).toLocaleString() : '—'}</td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>
      </div>

      {selectedRun && (
        <div className="panel p-5">
          <div className="mb-3 flex items-center text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
            Cost & Latency per Step — {selectedRun.rule_version}
            <InfoTooltip {...TOOLTIP_CONTENT.latencyPerStep} />
          </div>
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
            <div className="panel-muted p-3">
              <div className="flex items-center text-[11px]" style={{ color: 'var(--text-muted)' }}>Avg ₹/Claim <InfoTooltip {...TOOLTIP_CONTENT.evalCost} /></div>
              <div className="font-mono-num mt-1 text-base font-semibold">{fmtInrCost(selectedRun.avg_cost_inr)}</div>
            </div>
            <div className="panel-muted p-3">
              <div className="text-[11px]" style={{ color: 'var(--text-muted)' }}>Total Run Cost</div>
              <div className="font-mono-num mt-1 text-base font-semibold">{fmtInrCost(selectedRun.total_cost_inr)}</div>
            </div>
            <div className="panel-muted p-3">
              <div className="flex items-center text-[11px]" style={{ color: 'var(--text-muted)' }}>P95 Latency <InfoTooltip {...TOOLTIP_CONTENT.p95AiTat} /></div>
              <div className="font-mono-num mt-1 text-base font-semibold" style={{ color: 'var(--accent-text)' }}>{fmtMs(selectedRun.p95_total_ms)}</div>
            </div>
            <div className="panel-muted p-3">
              <div className="text-[11px]" style={{ color: 'var(--text-muted)' }}>Evaluated Claims</div>
              <div className="font-mono-num mt-1 text-base font-semibold">{selectedRun.claim_count ?? 0}</div>
            </div>
          </div>
          <StageLatencyChart timings={selectedRun.avg_stage_timings_ms} />
        </div>
      )}

      {selectedRun && (
        <div className="panel overflow-hidden">
          <div className="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-3" style={{ borderColor: 'var(--border-subtle)' }}>
            <h3 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
              Per-Claim Breakdown ({filteredPerClaimResults.length})
            </h3>
            <div className="flex gap-1.5 text-xs">
              {[['all', 'All'], ['pass', 'Exact Pass'], ['fail', 'Diff / Fail']].map(([k, lbl]) => (
                <button
                  key={k}
                  type="button"
                  onClick={() => setPassFailFilter(k)}
                  className="rounded-md px-2.5 py-1 font-medium cursor-pointer"
                  style={{
                    backgroundColor: passFailFilter === k ? 'var(--accent)' : 'var(--bg-elevated)',
                    color: passFailFilter === k ? '#FFFFFF' : 'var(--text-secondary)',
                  }}
                >
                  {lbl}
                </button>
              ))}
            </div>
          </div>
          <div className="overflow-x-auto">
            <table className="min-w-full text-xs">
              <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                <tr>
                  <SortableTh label="Claim ID" sortKey="claim_id" sortState={evalSort} onSort={toggleEvalSort} />
                  <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Expected</th>
                  <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Actual</th>
                  <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Match</th>
                  <SortableTh label="Expected ₹" sortKey="expected_payable" sortState={evalSort} onSort={toggleEvalSort} align="right" />
                  <SortableTh label="Actual ₹" sortKey="actual_payable" sortState={evalSort} onSort={toggleEvalSort} align="right" />
                  <SortableTh label="Diff ₹" sortKey="abs_error" sortState={evalSort} onSort={toggleEvalSort} align="right" />
                  <th className="px-4 py-2.5 text-center text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Exact</th>
                  <th className="px-4 py-2.5 text-right text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Fields</th>
                </tr>
              </thead>
              <tbody>
                {filteredPerClaimResults.map((c) => (
                  <tr
                    key={c.claim_id}
                    style={{
                      borderBottom: '1px solid var(--border-subtle)',
                      backgroundColor: c.exact_match ? 'transparent' : 'var(--danger-soft)',
                    }}
                  >
                    <td className="font-mono-num px-4 py-2.5 font-medium" style={{ color: 'var(--text-primary)' }}>
                      <span className="inline-flex items-center gap-1">{c.claim_id}<CopyButton value={c.claim_id} label="Copy Claim ID" /></span>
                    </td>
                    <td className="px-4 py-2.5"><Badge dot tone={decisionTone(c.expected_decision)}>{c.expected_decision}</Badge></td>
                    <td className="px-4 py-2.5">{c.found ? <Badge dot tone={decisionTone(c.actual_decision)}>{c.actual_decision || '—'}</Badge> : <Badge dot tone="red">missing</Badge>}</td>
                    <td className="px-4 py-2.5"><Badge tone={c.decision_match ? 'green' : 'red'}>{c.decision_match ? 'yes' : 'no'}</Badge></td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{fmtMoney(c.expected_payable)}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{fmtMoney(c.actual_payable)}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right font-semibold" style={{ color: Number(c.abs_error) > 0 ? 'var(--danger-text)' : 'var(--success-text)' }}>{fmtMoney(c.abs_error)}</td>
                    <td className="px-4 py-2.5 text-center"><Badge tone={c.exact_match ? 'green' : 'amber'}>{c.exact_match ? 'exact' : 'diff'}</Badge></td>
                    <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: 'var(--text-muted)' }}>{c.fields_matched}/{c.fields_total}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </div>
  );
}

function ClaimDetailView({ claimId, onBack }) {
  const [data, setData] = useState(null);
  const [error, setError] = useState('');
  const [selectedDocId, setSelectedDocId] = useState(null);
  const [targetPage, setTargetPage] = useState(1);
  const [docBlob, setDocBlob] = useState(null);
  const [expandedRule, setExpandedRule] = useState(null);
  const [activeTab, setActiveTab] = useState('line_items');
  const [showPageOcr, setShowPageOcr] = useState(false);

  const [categoryFilter, setCategoryFilter] = useState('');
  const [deductedOnly, setDeductedOnly] = useState(false);
  const { sortState: liSort, toggleSort: toggleLiSort } = useTableSort('', 'none');

  const [decision, setDecision] = useState('approve');
  const [payable, setPayable] = useState('0');
  const [overrideReason, setOverrideReason] = useState('');
  const [saveMsg, setSaveMsg] = useState('');
  const [saving, setSaving] = useState(false);
  const [readjudicating, setReadjudicating] = useState(false);
  const [updatingNetwork, setUpdatingNetwork] = useState(false);

  const [copilotOpen, setCopilotOpen] = useState(false);
  const [chatMessages, setChatMessages] = useState([]);
  const [chatInput, setChatInput] = useState('');
  const [chatBusy, setChatBusy] = useState(false);
  const [chatError, setChatError] = useState('');

  useEffect(() => {
    setChatMessages([]);
    setChatInput('');
    setChatError('');
    setChatBusy(false);
  }, [claimId]);

  const load = useCallback(async () => {
    setError('');
    try {
      const detail = await getClaimDetail(claimId);
      setData(detail);
      setDecision(detail.claim.decision || 'approve');
      setPayable(String(detail.claim.payable_amount ?? 0));
      if (detail.documents?.length && !selectedDocId) {
        setSelectedDocId(detail.documents[0].id);
      }
    } catch (err) {
      setError(err.message);
    }
  }, [claimId, selectedDocId]);

  useEffect(() => { load(); }, [load]);

  useEffect(() => {
    let active = true;
    let urlToRevoke = null;
    if (!selectedDocId) { setDocBlob(null); return; }
    fetchDocumentBlob(claimId, selectedDocId)
      .then((res) => { urlToRevoke = res.url; if (active) setDocBlob(res); })
      .catch(() => { if (active) setDocBlob(null); });
    return () => { active = false; if (urlToRevoke) URL.revokeObjectURL(urlToRevoke); };
  }, [claimId, selectedDocId]);

  const lineItems = useMemo(() => (Array.isArray(data?.line_items) ? data.line_items : []), [data]);
  const lineItemCategories = useMemo(() => Array.from(new Set(lineItems.map((x) => x.charge_category).filter(Boolean))).sort(), [lineItems]);

  const visibleLineItems = useMemo(() => {
    const filtered = lineItems.filter((li) => {
      if (categoryFilter && li.charge_category !== categoryFilter) return false;
      if (deductedOnly && !(Number(li.deducted_amount || 0) > 0)) return false;
      return true;
    });
    if (!liSort.key || liSort.dir === 'none') return filtered;
    const mult = liSort.dir === 'asc' ? 1 : -1;
    return [...filtered].sort((a, b) => {
      if (liSort.key === 'description' || liSort.key === 'charge_category') {
        return String(a[liSort.key] || '').localeCompare(String(b[liSort.key] || '')) * mult;
      }
      return (Number(a[liSort.key] || 0) - Number(b[liSort.key] || 0)) * mult;
    });
  }, [lineItems, categoryFilter, deductedOnly, liSort]);

  async function handleSaveDecision(e) {
    e.preventDefault();
    setSaveMsg('');
    setError('');
    const nextPayable = Number(payable);
    const isChanged =
      String(decision || '').toLowerCase() !== String(data?.claim?.decision || '').toLowerCase() ||
      Number(nextPayable) !== Number(data?.claim?.payable_amount ?? null);
    if (isChanged && !overrideReason.trim()) {
      setError('Please enter a brief reason explaining why you are overriding the decision or payable amount.');
      return;
    }
    setSaving(true);
    try {
      await submitDecision(claimId, { decision, payable_amount: nextPayable, override_reason: overrideReason.trim() || null });
      setOverrideReason('');
      setSaveMsg('Decision saved and queued for Core System sync.');
      await load();
    } catch (err) {
      setError(err.message);
    } finally {
      setSaving(false);
    }
  }

  async function handleSoapRetry() {
    setError(''); setSaveMsg('');
    try { await retrySoapSync(claimId); setSaveMsg('Core System sync reset to pending.'); await load(); }
    catch (err) { setError(err.message); }
  }

  async function handleSoapReconcile() {
    setError(''); setSaveMsg('');
    try { const res = await reconcileSoapSync(claimId); setSaveMsg(`Core System reconciled: ${res.core_status_raw || res.coreStatusRaw || 'ok'}`); await load(); }
    catch (err) { setError(err.message); }
  }

  async function handleSetNetwork(isNetwork) {
    setError(''); setSaveMsg(''); setUpdatingNetwork(true);
    try {
      await updateClaimNetwork(claimId, isNetwork);
      setSaveMsg(`Hospital network status set to ${isNetwork ? 'Network' : 'Non-Network'} and claim re-adjudicated.`);
      await load();
    } catch (err) { setError(err.message); } finally { setUpdatingNetwork(false); }
  }

  async function handleReadjudicate(options = {}) {
    setError(''); setSaveMsg(''); setReadjudicating(true);
    try {
      const res = await readjudicateClaim(claimId, options);
      if (res.requeued) setSaveMsg(res.reason || 'Re-queued for reprocessing.');
      else if (res.updated) setSaveMsg(`Re-adjudicated to v${res.decision_version}: ${res.decision} (${fmtMoney(res.payable_amount)}).`);
      else setSaveMsg(res.reason || 'No changes detected.');
      await load();
    } catch (err) { setError(err.message); } finally { setReadjudicating(false); }
  }

  if (!data) {
    return (
      <div className="space-y-4">
        <button onClick={onBack} className="btn-secondary px-3 py-1.5 text-xs">← Back to queue</button>
        {error ? (
          <div className="rounded-lg border px-4 py-3 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>{error}</div>
        ) : (
          <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
            <div className="panel p-4"><div className="skeleton-shimmer h-[480px] w-full" /></div>
            <div className="space-y-3">
              <div className="panel p-4"><div className="skeleton-shimmer h-20 w-full" /></div>
              <div className="panel p-4"><div className="skeleton-shimmer h-40 w-full" /></div>
            </div>
          </div>
        )}
      </div>
    );
  }

  const { claim, documents, pages = [], field_citations = {}, fraud_flags, audit_events, adjudications = [], soap_sync_record } = data;
  const fraudEvidence = Array.isArray(claim.fraud_evidence) ? claim.fraud_evidence : [];
  const activePage = pages.find((p) => p.document_id === selectedDocId && p.page_number === targetPage) || null;
  const hasDistinctOcrText = activePage?.raw_script_text && activePage?.english_text && activePage.raw_script_text.trim() !== activePage.english_text.trim();

  function findDocumentForCitation(li) {
    if (!documents?.length) return null;
    const filename = (li.document_filename || '').trim();
    if (filename) {
      const lower = filename.toLowerCase();
      const exact = documents.find((d) => (d.original_filename || '').toLowerCase() === lower);
      if (exact) return exact;
      const base = lower.split(/[\\/]/).pop();
      const byBase = documents.find((d) => (d.original_filename || '').toLowerCase().split(/[\\/]/).pop() === base);
      if (byBase) return byBase;
    }
    return li.document_id ? documents.find((d) => d.id === li.document_id) || null : null;
  }

  function handleJumpToFieldCitation(cite) {
    if (!cite) return;
    if (cite.document_id) { setSelectedDocId(cite.document_id); setTargetPage(cite.page_number || 1); return; }
    const match = findDocumentForCitation({ document_filename: cite.document_filename, source_page: cite.page_number });
    if (match) { setSelectedDocId(match.id); setTargetPage(cite.page_number || 1); }
  }

  function handleJumpToCitation(li) {
    const match = findDocumentForCitation(li);
    if (!match) return;
    setSelectedDocId(match.id);
    setTargetPage(li.source_page || 1);
  }

  async function handleSendChat(rawText) {
    const text = String(rawText ?? chatInput).trim();
    if (!text || chatBusy) return;
    setChatError('');
    const historyPayload = chatMessages.slice(-6).map((m) => ({ role: m.role === 'assistant' ? 'assistant' : 'user', content: m.text }));
    setChatMessages((prev) => [...prev, { id: `u-${Date.now()}`, role: 'user', text }]);
    setChatInput('');
    setChatBusy(true);
    try {
      const reply = await askClaimCopilot(claimId, text, historyPayload);
      setChatMessages((prev) => [...prev, {
        id: `a-${Date.now()}`,
        role: 'assistant',
        text: reply.answer,
        document_citations: Array.isArray(reply.document_citations) ? reply.document_citations : [],
        policy_citations: Array.isArray(reply.policy_citations) ? reply.policy_citations : [],
        tokens_in: reply.tokens_in ?? 0,
        tokens_out: reply.tokens_out ?? 0,
        estimated_cost_inr: reply.estimated_cost_inr ?? 0,
      }]);
    } catch (err) {
      setChatError(err.message || 'Copilot is temporarily unavailable.');
    } finally {
      setChatBusy(false);
    }
  }

  const effNet = claim.effective_network_hospital ?? claim.network_hospital;
  const isNetUnknown = effNet === null || effNet === undefined;
  const isNet = effNet === true;
  const isDaycare = String(claim.claim_type || '').toLowerCase() === 'daycare';

  return (
    <div className="space-y-4">
      <div className="panel flex flex-wrap items-center justify-between gap-3 p-4">
        <div className="flex items-center gap-3">
          <button onClick={onBack} className="btn-secondary px-3 py-1.5 text-xs">← Queue</button>
          <div>
            <div className="flex items-center gap-1.5">
              <h2 className="font-mono-num text-base font-semibold" style={{ color: 'var(--text-primary)' }}>{claim.external_claim_id}</h2>
              <CopyButton value={claim.external_claim_id} label="Copy Claim ID" />
            </div>
            <div className="mt-0.5 flex flex-wrap items-center gap-x-2 text-xs" style={{ color: 'var(--text-muted)' }}>
              <span className="inline-flex items-center gap-1">
                Policy: <span className="font-mono-num font-medium" style={{ color: 'var(--text-secondary)' }}>{claim.policy_number}</span>
                <CopyButton value={claim.policy_number} label="Copy Policy #" />
              </span>
              <span>·</span>
              <span className="inline-flex items-center">
                Rule: <strong className="ml-1 font-mono-num" style={{ color: 'var(--text-primary)' }}>{claim.rule_version}</strong>
                <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} />
              </span>
              <span>·</span>
              <span className="font-mono-num">v{claim.decision_version}</span>
            </div>
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <button type="button" onClick={() => handleReadjudicate()} disabled={readjudicating || claim.status === 'processing'} className="btn-outline-accent px-3 py-1.5 text-xs">
            {readjudicating ? 'Running…' : claim.status === 'failed' ? 'Retry' : 'Re-adjudicate'}
          </button>
          <span className="inline-flex items-center">
            <Badge tone={isDaycare ? 'violet' : 'slate'}>{claimTypeLabel(claim.claim_type)}</Badge>
            {isDaycare && <InfoTooltip {...TOOLTIP_CONTENT.daycare} />}
          </span>
          <Badge dot tone={claim.status === 'ready' ? 'green' : claim.status === 'failed' ? 'red' : 'blue'}>{claim.status}</Badge>
          {claim.decision && (
            <span className="inline-flex items-center">
              <Badge dot tone={decisionTone(claim.decision)}>{claim.decision}</Badge>
              {claim.decision === 'query' && <InfoTooltip {...TOOLTIP_CONTENT.query} />}
            </span>
          )}
          {fraud_flags?.map((f) => <Badge key={f} dot tone="red">{f}</Badge>)}
        </div>
      </div>

      {error && <div className="rounded-lg border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>{error}</div>}
      {saveMsg && <div className="rounded-lg border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--success-soft)', borderColor: 'var(--success-border)', color: 'var(--success-text)' }}>{saveMsg}</div>}

      <div className="grid grid-cols-1 gap-4 lg:grid-cols-12 lg:items-start">
        {/* Sticky Document Viewer fills viewport height cleanly with no wasted whitespace */}
        <div className="panel p-3.5 lg:col-span-6 lg:sticky lg:top-20">
          <div className="mb-2.5 flex flex-wrap items-center gap-2">
            <h3 className="mr-auto text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Documents</h3>
            {documents.map((doc) => (
              <button
                key={doc.id}
                onClick={() => { setSelectedDocId(doc.id); setTargetPage(1); }}
                className="rounded-md px-2.5 py-1 text-xs font-medium cursor-pointer"
                style={{
                  background: selectedDocId === doc.id ? 'var(--accent-gradient)' : 'var(--bg-elevated)',
                  color: selectedDocId === doc.id ? '#FFFFFF' : 'var(--text-secondary)',
                }}
              >
                {doc.original_filename}
              </button>
            ))}
          </div>
          <div
            className="overflow-hidden rounded-lg border"
            style={{
              height: 'clamp(480px, calc(100vh - 190px), 780px)',
              backgroundColor: 'var(--bg-input)',
              borderColor: 'var(--border-subtle)',
            }}
          >
            {docBlob ? (
              docBlob.type.startsWith('image/') ? (
                <img src={docBlob.url} alt="Claim document" className="h-full w-full object-contain" />
              ) : (
                <iframe key={`${selectedDocId}-${targetPage}-${docBlob.url}`} src={`${docBlob.url}#page=${targetPage}`} title="Claim document PDF" className="h-full w-full" />
              )
            ) : (
              <div className="flex h-full items-center justify-center text-sm" style={{ color: 'var(--text-muted)' }}>No document preview available</div>
            )}
          </div>
          {hasDistinctOcrText && (
            <div className="panel-muted mt-2.5 p-2.5 text-xs">
              <button type="button" onClick={() => setShowPageOcr((v) => !v)} className="flex w-full items-center justify-between font-medium cursor-pointer" style={{ color: 'var(--text-primary)' }}>
                <span>Extracted Page Text · p.{activePage.page_number} ({activePage.detected_language})</span>
                <span style={{ color: 'var(--accent-text)' }}>{showPageOcr ? 'Hide' : 'Show'}</span>
              </button>
              {showPageOcr && (
                <div className="mt-2 grid grid-cols-1 gap-2 md:grid-cols-2">
                  <div>
                    <div className="mb-1 text-[11px]" style={{ color: 'var(--text-muted)' }}>Original Script</div>
                    <pre className="max-h-36 overflow-auto whitespace-pre-wrap rounded p-2" style={{ backgroundColor: 'var(--bg-input)', color: 'var(--text-secondary)' }}>{activePage.raw_script_text}</pre>
                  </div>
                  <div>
                    <div className="mb-1 text-[11px]" style={{ color: 'var(--text-muted)' }}>English Text</div>
                    <pre className="max-h-36 overflow-auto whitespace-pre-wrap rounded p-2" style={{ backgroundColor: 'var(--bg-input)', color: 'var(--text-secondary)' }}>{activePage.english_text}</pre>
                  </div>
                </div>
              )}
            </div>
          )}
        </div>

        {/* Right Review Panel — tightly organized to avoid empty space */}
        <div className="space-y-3.5 lg:col-span-6">
          {/* Unified Financial Summary + Breakdown Bar */}
          <div className="panel p-4 space-y-3">
            <div className="grid grid-cols-3 gap-3">
              <div>
                <div className="text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Billed</div>
                <div className="font-mono-num mt-0.5 text-base font-semibold">{fmtMoney(claim.billed_amount)}</div>
              </div>
              <div>
                <div className="text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Deducted</div>
                <div className="font-mono-num mt-0.5 text-base font-semibold" style={{ color: 'var(--danger-text)' }}>{fmtMoney(claim.deducted_amount)}</div>
              </div>
              <div>
                <div className="text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Payable</div>
                <div className="font-mono-num mt-0.5 text-base font-semibold" style={{ color: 'var(--success-text)' }}>{fmtMoney(claim.payable_amount)}</div>
              </div>
            </div>
            <div className="border-t pt-3" style={{ borderColor: 'var(--border-subtle)' }}>
              <PayableBreakdownBar billed={claim.billed_amount} payable={claim.payable_amount} deducted={claim.deducted_amount} />
            </div>
          </div>

          {claim.decision_reason && (
            <div className="rounded-lg border p-3" style={{ backgroundColor: 'var(--info-soft)', borderColor: 'var(--info-border)' }}>
              <div className="text-xs font-semibold" style={{ color: 'var(--info-text)' }}>Decision Reason</div>
              <p className="mt-1 text-xs leading-relaxed" style={{ color: 'var(--text-primary)' }}>{claim.decision_reason}</p>
            </div>
          )}

          {/* Extracted Fields — compact 3-col grid on xl */}
          {claim.extracted_fields && (
            <div className="panel p-3.5">
              <div className="mb-2 text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
                Extracted Fields <span className="font-normal" style={{ color: 'var(--text-muted)' }}>(click citation to jump)</span>
              </div>
              <div className="grid grid-cols-2 gap-2 text-xs sm:grid-cols-3">
                {[
                  ['patient_name', 'Patient Name', claim.extracted_fields.patient_name],
                  ['patient_age', 'Patient Age', claim.extracted_fields.patient_age],
                  ['hospital_name', 'Hospital', claim.extracted_fields.hospital_name],
                  ['admission_date', 'Admission', claim.extracted_fields.admission_date],
                  ['discharge_date', 'Discharge', claim.extracted_fields.discharge_date],
                  ['length_of_stay_days', 'LOS', claim.extracted_fields.length_of_stay_days != null ? `${claim.extracted_fields.length_of_stay_days} day(s)` : null],
                  ['primary_diagnosis', 'Diagnosis', claim.extracted_fields.primary_diagnosis],
                  ['room_category', 'Room', claim.extracted_fields.room_category],
                  ['printed_bill_total', 'Total Billed', (claim.extracted_fields.printed_bill_total ?? claim.extracted_fields.total_billed) != null ? fmtMoney(claim.extracted_fields.printed_bill_total ?? claim.extracted_fields.total_billed) : null],
                ].map(([key, label, value]) => {
                  const cite = field_citations?.[key] || (key === 'printed_bill_total' ? field_citations?.total_billed : null);
                  if (value === null || value === undefined || value === '') return null;
                  return (
                    <div key={key} className="panel-muted px-2.5 py-1.5">
                      <div className="text-[10px]" style={{ color: 'var(--text-muted)' }}>{label}</div>
                      <div className="mt-0.5 flex flex-wrap items-center justify-between gap-1">
                        <span className={key === 'printed_bill_total' ? 'font-mono-num font-semibold' : 'font-medium truncate'}>{String(value)}</span>
                        {cite && (
                          <button type="button" onClick={() => handleJumpToFieldCitation(cite)} className="text-[10px] hover:underline cursor-pointer" style={{ color: 'var(--accent-text)' }}>
                            [p.{cite.page_number || 1}]
                          </button>
                        )}
                      </div>
                    </div>
                  );
                })}
              </div>
            </div>
          )}

          {/* Network toggle */}
          <div
            className="rounded-lg border p-3"
            style={{
              backgroundColor: isNetUnknown ? 'var(--warning-soft)' : 'var(--bg-surface)',
              borderColor: isNetUnknown ? 'var(--warning-border)' : 'var(--border-subtle)',
            }}
          >
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="flex flex-wrap items-center gap-2 text-xs">
                <span className="inline-flex items-center font-semibold" style={{ color: 'var(--text-primary)' }}>
                  Hospital Network <InfoTooltip {...TOOLTIP_CONTENT.nonNetwork} />
                </span>
                <Badge dot tone={isNetUnknown ? 'amber' : isNet ? 'green' : 'red'}>
                  {isNetUnknown ? 'Unknown' : isNet ? 'Network' : 'Non-Network'}
                </Badge>
              </div>
              <div className="flex gap-2">
                <button
                  type="button"
                  disabled={updatingNetwork || claim.status === 'processing'}
                  onClick={() => handleSetNetwork(true)}
                  className="rounded-md px-3 py-1 text-xs font-medium cursor-pointer disabled:opacity-50"
                  style={{
                    backgroundColor: isNet ? 'var(--success)' : 'var(--bg-elevated)',
                    color: isNet ? '#FFFFFF' : 'var(--text-secondary)',
                    border: `1px solid ${isNet ? 'var(--success)' : 'var(--border-subtle)'}`,
                  }}
                >
                  Network
                </button>
                <button
                  type="button"
                  disabled={updatingNetwork || claim.status === 'processing'}
                  onClick={() => handleSetNetwork(false)}
                  className="rounded-md px-3 py-1 text-xs font-medium cursor-pointer disabled:opacity-50"
                  style={{
                    backgroundColor: effNet === false ? 'var(--danger)' : 'var(--bg-elevated)',
                    color: effNet === false ? '#FFFFFF' : 'var(--text-secondary)',
                    border: `1px solid ${effNet === false ? 'var(--danger)' : 'var(--border-subtle)'}`,
                  }}
                >
                  Non-Network
                </button>
              </div>
            </div>
          </div>

          {/* Officer Decision + Core System Sync */}
          <form onSubmit={handleSaveDecision} className="panel space-y-3 p-4">
            <h3 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Officer Decision</h3>
            <div className="grid grid-cols-2 gap-3">
              <div>
                <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Decision</label>
                <select value={decision} onChange={(e) => setDecision(e.target.value)} className="field-input mt-1 w-full px-3 py-1.5 text-sm">
                  <option value="approve">approve</option>
                  <option value="partial">partial</option>
                  <option value="reject">reject</option>
                  <option value="query">query</option>
                </select>
              </div>
              <div>
                <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Payable Amount (₹)</label>
                <input type="number" step="0.01" min="0" value={payable} onChange={(e) => setPayable(e.target.value)} className="field-input font-mono-num mt-1 w-full px-3 py-1.5 text-sm" />
              </div>
            </div>
            <div>
              <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Override Reason (required if changed)</label>
              <input type="text" value={overrideReason} onChange={(e) => setOverrideReason(e.target.value)} placeholder="Reason for adjustment..." className="field-input mt-1 w-full px-3 py-1.5 text-sm" />
            </div>
            <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
              <button type="submit" disabled={saving} className="btn-primary px-4 py-1.5 text-sm">{saving ? 'Saving…' : 'Save Decision'}</button>
              <div className="flex items-center gap-2 text-xs">
                {soap_sync_record && (
                  <>
                    <span style={{ color: 'var(--text-muted)' }}>Core System:</span>
                    <Badge dot tone={soap_sync_record.soap_status === 'synced' ? 'green' : soap_sync_record.soap_status === 'failed' ? 'red' : 'amber'}>{soap_sync_record.soap_status}</Badge>
                    {soap_sync_record.soap_status === 'failed' && (
                      <button type="button" onClick={handleSoapRetry} className="rounded-md px-2.5 py-1 font-medium text-white cursor-pointer" style={{ backgroundColor: 'var(--warning)' }}>Retry Sync</button>
                    )}
                  </>
                )}
                <button type="button" onClick={handleSoapReconcile} className="btn-secondary px-2.5 py-1 text-xs">Reconcile</button>
              </div>
            </div>
          </form>

          {fraudEvidence.length > 0 && (
            <div className="rounded-lg border p-3.5" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)' }}>
              <h3 className="mb-1.5 text-xs font-semibold" style={{ color: 'var(--danger-text)' }}>Fraud Evidence</h3>
              <pre className="max-h-36 overflow-auto text-xs">{JSON.stringify(fraudEvidence, null, 2)}</pre>
            </div>
          )}

          {/* Copilot */}
          <div className="panel overflow-hidden">
            <button type="button" onClick={() => setCopilotOpen((v) => !v)} className="flex w-full items-center justify-between px-4 py-3 text-left cursor-pointer">
              <div>
                <div className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Ask Drishti — Claim Copilot</div>
                <div className="text-[11px]" style={{ color: 'var(--text-muted)' }}>Grounded on documents & {claim.rule_version} policy clauses · Read-only</div>
              </div>
              <Badge tone="teal">{copilotOpen ? 'Collapse' : 'Open'}</Badge>
            </button>
            {copilotOpen && (
              <div className="space-y-3 border-t p-4" style={{ borderColor: 'var(--border-subtle)' }}>
                <div className="flex flex-wrap gap-1.5">
                  {[
                    'Explain every deduction with exact policy clauses',
                    'Check if patient details, dates, and totals match across all pages',
                    'Summarize key findings and any fraud/query flags for sign-off',
                  ].map((prompt) => (
                    <button
                      key={prompt}
                      type="button"
                      disabled={chatBusy}
                      onClick={() => handleSendChat(prompt)}
                      className="rounded-md border px-2.5 py-1 text-[11px] font-medium cursor-pointer disabled:opacity-50"
                      style={{ backgroundColor: 'var(--accent-soft)', borderColor: 'var(--accent-border)', color: 'var(--accent-text)' }}
                    >
                      {prompt}
                    </button>
                  ))}
                </div>
                {chatMessages.length > 0 && (
                  <div className="max-h-64 space-y-2 overflow-y-auto pr-1">
                    {chatMessages.map((msg) => (
                      <div
                        key={msg.id}
                        className="rounded-lg p-2.5 text-xs"
                        style={{
                          marginLeft: msg.role === 'user' ? '2rem' : '0',
                          backgroundColor: msg.role === 'user' ? 'var(--bg-elevated)' : 'var(--bg-input)',
                          border: '1px solid var(--border-subtle)',
                        }}
                      >
                        <div className="whitespace-pre-wrap leading-relaxed">{msg.text}</div>
                        {msg.role === 'assistant' && msg.document_citations?.length > 0 && (
                          <div className="mt-2 flex flex-wrap gap-1.5">
                            {msg.document_citations.map((cite, idx) => (
                              <button
                                key={`${msg.id}-d-${idx}`}
                                type="button"
                                onClick={() => handleJumpToCitation({ document_filename: cite.filename, source_page: cite.page })}
                                className="rounded border px-2 py-0.5 text-[11px] cursor-pointer"
                                style={{ backgroundColor: 'var(--info-soft)', borderColor: 'var(--info-border)', color: 'var(--info-text)' }}
                              >
                                {cite.filename} · p.{cite.page}
                              </button>
                            ))}
                          </div>
                        )}
                        {msg.role === 'assistant' && msg.policy_citations?.length > 0 && (
                          <div className="mt-2 space-y-1">
                            {msg.policy_citations.map((pc, idx) => (
                              <div key={`${msg.id}-p-${idx}`} className="rounded border px-2 py-1 text-[11px]" style={{ backgroundColor: 'var(--accent-soft)', borderColor: 'var(--accent-border)' }}>
                                <strong style={{ color: 'var(--accent-text)' }}>{pc.clause}</strong>{pc.title ? ` · ${pc.title}` : ''}
                                {pc.relevance && <div className="mt-0.5" style={{ color: 'var(--text-secondary)' }}>{pc.relevance}</div>}
                              </div>
                            ))}
                          </div>
                        )}
                        {msg.role === 'assistant' && (
                          <div className="font-mono-num mt-1 text-[10px]" style={{ color: 'var(--text-faint)' }}>
                            {msg.tokens_in} / {msg.tokens_out} tokens · {fmtInrCost(msg.estimated_cost_inr)}
                          </div>
                        )}
                      </div>
                    ))}
                  </div>
                )}
                {chatError && <div className="rounded-lg border px-2.5 py-1.5 text-xs" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>{chatError}</div>}
                <form onSubmit={(e) => { e.preventDefault(); handleSendChat(chatInput); }} className="flex gap-2">
                  <input type="text" value={chatInput} maxLength={1000} onChange={(e) => setChatInput(e.target.value)} placeholder="Ask about this claim..." className="field-input flex-1 px-3 py-1.5 text-xs" />
                  <button type="submit" disabled={chatBusy || !chatInput.trim()} className="btn-primary px-3.5 py-1.5 text-xs">{chatBusy ? 'Asking…' : 'Ask'}</button>
                </form>
              </div>
            )}
          </div>
        </div>
      </div>

      {/* Balanced 2-column Analytics + Audit Trail Row (zero wasted vertical space) */}
      <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
        <CategorySpendBars lineItems={lineItems} />
        <div className="panel p-4">
          <h3 className="mb-2.5 text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>Audit Trail ({audit_events.length})</h3>
          <div className="max-h-48 space-y-2 overflow-y-auto text-xs pr-1">
            {audit_events.length === 0 ? (
              <p style={{ color: 'var(--text-muted)' }}>No audit events yet.</p>
            ) : (
              audit_events.map((ev) => (
                <div key={ev.id} className="panel-muted p-2.5">
                  <div className="flex justify-between font-medium">
                    <span>{ev.event_type}</span>
                    <span className="font-mono-num text-[10px]" style={{ color: 'var(--text-muted)' }}>{new Date(ev.created_at).toLocaleString()}</span>
                  </div>
                  <div className="mt-0.5 text-[11px]" style={{ color: 'var(--text-muted)' }}>by {ev.actor_label} ({ev.actor_type})</div>
                </div>
              ))
            )}
          </div>
        </div>
      </div>

      {/* Line Items / Pages / Versions */}
      <div className="panel p-4">
        <div className="mb-3 flex flex-wrap items-center justify-between gap-2 border-b pb-3" style={{ borderColor: 'var(--border-subtle)' }}>
          <div className="flex flex-wrap gap-1.5">
            {[['line_items', `Line Items (${lineItems.length})`], ['pages', `Extracted Pages (${pages.length})`], ['snapshots', `Adjudication Versions (${adjudications.length})`]].map(([k, lbl]) => (
              <button
                key={k}
                onClick={() => setActiveTab(k)}
                className="rounded-md px-3 py-1.5 text-xs font-medium cursor-pointer"
                style={{
                  backgroundColor: activeTab === k ? 'var(--accent)' : 'var(--bg-elevated)',
                  color: activeTab === k ? '#FFFFFF' : 'var(--text-secondary)',
                }}
              >
                {lbl}
              </button>
            ))}
          </div>
          {activeTab === 'line_items' && (
            <div className="flex flex-wrap items-center gap-2 text-xs">
              <select value={categoryFilter} onChange={(e) => setCategoryFilter(e.target.value)} className="field-input px-2.5 py-1 text-xs">
                <option value="">All categories</option>
                {lineItemCategories.map((c) => <option key={c} value={c}>{c}</option>)}
              </select>
              <label
                className="inline-flex items-center gap-1.5 rounded-md border px-2.5 py-1 cursor-pointer select-none"
                style={{
                  backgroundColor: deductedOnly ? 'var(--danger-soft)' : 'var(--bg-elevated)',
                  borderColor: deductedOnly ? 'var(--danger-border)' : 'var(--border-subtle)',
                  color: deductedOnly ? 'var(--danger-text)' : 'var(--text-secondary)',
                }}
              >
                <input type="checkbox" checked={deductedOnly} onChange={(e) => setDeductedOnly(e.target.checked)} />
                Deducted only
              </label>
              <span className="font-mono-num text-[11px]" style={{ color: 'var(--text-muted)' }}>{visibleLineItems.length}/{lineItems.length}</span>
            </div>
          )}
        </div>

        {activeTab === 'line_items' && (
          <div className="overflow-x-auto">
            <div className="mb-2 flex flex-wrap items-center gap-4 text-[11px]" style={{ color: 'var(--text-muted)' }}>
              <span className="inline-flex items-center">Clause 4.2 <InfoTooltip {...TOOLTIP_CONTENT.clause42} /></span>
              <span className="inline-flex items-center">Clause 5.1 <InfoTooltip {...TOOLTIP_CONTENT.clause51} /></span>
            </div>
            <table className="min-w-full text-sm">
              <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                <tr>
                  <SortableTh label="Description" sortKey="description" sortState={liSort} onSort={toggleLiSort} />
                  <SortableTh label="Category" sortKey="charge_category" sortState={liSort} onSort={toggleLiSort} />
                  <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Source</th>
                  <SortableTh label="Billed ₹" sortKey="billed_amount" sortState={liSort} onSort={toggleLiSort} align="right" />
                  <SortableTh label="Deducted ₹" sortKey="deducted_amount" sortState={liSort} onSort={toggleLiSort} align="right" />
                  <SortableTh label="Payable ₹" sortKey="payable_amount" sortState={liSort} onSort={toggleLiSort} align="right" />
                  <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Rule / Citation</th>
                </tr>
              </thead>
              <tbody>
                {visibleLineItems.length === 0 ? (
                  <tr><td colSpan={7} className="px-4 py-6 text-center text-xs" style={{ color: 'var(--text-muted)' }}>No matching line items.</td></tr>
                ) : (
                  visibleLineItems.map((li) => (
                    <Fragment key={li.id}>
                      <tr style={{ borderBottom: '1px solid var(--border-subtle)' }}>
                        <td className="px-4 py-2.5">{li.description}</td>
                        <td className="px-4 py-2.5"><Badge tone="slate">{li.charge_category}</Badge></td>
                        <td className="px-4 py-2.5 text-xs">
                          {findDocumentForCitation(li) ? (
                            <button type="button" onClick={() => handleJumpToCitation(li)} className="hover:underline cursor-pointer" style={{ color: 'var(--accent-text)' }}>
                              {li.document_filename || 'View'} p.{li.source_page || 1}
                            </button>
                          ) : <span style={{ color: 'var(--text-muted)' }}>{li.document_filename || '—'} p.{li.source_page}</span>}
                        </td>
                        <td className="font-mono-num px-4 py-2.5 text-right">{fmtMoney(li.billed_amount)}</td>
                        <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: Number(li.deducted_amount) > 0 ? 'var(--danger-text)' : 'var(--text-muted)' }}>{fmtMoney(li.deducted_amount)}</td>
                        <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: 'var(--success-text)' }}>{fmtMoney(li.payable_amount)}</td>
                        <td className="px-4 py-2.5 text-xs">
                          <div className="flex flex-col items-start gap-1">
                            {(li.policy_citation?.clause || li.rule_trace_json?.policy_clause) && (
                              <span className="rounded px-1.5 py-0.5 text-[11px] font-medium" style={{ backgroundColor: 'var(--accent-soft)', color: 'var(--accent-text)' }}>
                                {li.policy_citation?.clause || li.rule_trace_json?.policy_clause}
                                {(li.policy_citation?.summary || li.rule_trace_json?.policy_rule_summary) ? ` — ${li.policy_citation?.summary || li.rule_trace_json?.policy_rule_summary}` : ''}
                              </span>
                            )}
                            <button onClick={() => setExpandedRule(expandedRule === li.id ? null : li.id)} className="hover:underline cursor-pointer" style={{ color: 'var(--info-text)' }}>
                              {li.deduction_rule_code || 'trace'}
                            </button>
                          </div>
                        </td>
                      </tr>
                      {expandedRule === li.id && (
                        <tr style={{ backgroundColor: 'var(--bg-elevated)' }}>
                          <td colSpan={7} className="space-y-2 px-4 py-3 text-xs">
                            <pre className="overflow-x-auto">{JSON.stringify(li.rule_trace_json, null, 2)}</pre>
                            {li.policy_citation && <pre className="overflow-x-auto" style={{ color: 'var(--success-text)' }}>{JSON.stringify(li.policy_citation, null, 2)}</pre>}
                          </td>
                        </tr>
                      )}
                    </Fragment>
                  ))
                )}
              </tbody>
            </table>
          </div>
        )}

        {activeTab === 'pages' && (
          <div className="space-y-3">
            {pages.length === 0 ? <p className="text-sm" style={{ color: 'var(--text-muted)' }}>No extracted pages yet.</p> : pages.map((p) => (
              <div key={p.id} className="panel-muted p-3 text-xs">
                <div className="mb-2 flex flex-wrap items-center gap-2">
                  <span className="font-semibold">Page {p.page_number}</span>
                  <Badge tone="blue">{p.page_type}</Badge>
                  <Badge tone="slate">lang: {p.detected_language}</Badge>
                  {p.is_handwritten && <Badge tone="amber">handwritten</Badge>}
                </div>
                <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                  <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded p-2" style={{ backgroundColor: 'var(--bg-input)' }}>{p.raw_script_text || '—'}</pre>
                  <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded p-2" style={{ backgroundColor: 'var(--bg-input)' }}>{p.english_text || '—'}</pre>
                </div>
              </div>
            ))}
          </div>
        )}

        {activeTab === 'snapshots' && (
          <div className="overflow-x-auto">
            <table className="min-w-full text-sm">
              <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                <tr className="text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>
                  <th className="px-4 py-2.5">Version</th>
                  <th className="px-4 py-2.5">Rule</th>
                  <th className="px-4 py-2.5">Decision</th>
                  <th className="px-4 py-2.5 text-right">Billed</th>
                  <th className="px-4 py-2.5 text-right">Deducted</th>
                  <th className="px-4 py-2.5 text-right">Payable</th>
                  <th className="px-4 py-2.5">Fraud Flags</th>
                  <th className="px-4 py-2.5">Created</th>
                </tr>
              </thead>
              <tbody>
                {adjudications.map((a) => (
                  <tr key={a.id} style={{ borderBottom: '1px solid var(--border-subtle)' }}>
                    <td className="font-mono-num px-4 py-2.5 font-medium">v{a.decision_version}</td>
                    <td className="px-4 py-2.5"><Badge tone={String(a.rule_version || '').includes('v2') ? 'violet' : 'blue'}>{a.rule_version}</Badge></td>
                    <td className="px-4 py-2.5"><Badge dot tone={decisionTone(a.decision)}>{a.decision}</Badge></td>
                    <td className="font-mono-num px-4 py-2.5 text-right">{fmtMoney(a.billed_amount)}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: 'var(--danger-text)' }}>{fmtMoney(a.deducted_amount)}</td>
                    <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: 'var(--success-text)' }}>{fmtMoney(a.payable_amount)}</td>
                    <td className="px-4 py-2.5">{a.fraud_flags?.length ? a.fraud_flags.map((f) => <Badge key={f} dot tone="red">{f}</Badge>) : '—'}</td>
                    <td className="px-4 py-2.5 text-xs" style={{ color: 'var(--text-muted)' }}>{new Date(a.created_at).toLocaleString()}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>
    </div>
  );
}

export default function App() {
  const [theme, setTheme] = useState(getInitialTheme);
  const [user, setUser] = useState(() => (getToken() ? getStoredUser() : null));
  const [topTab, setTopTab] = useState('claims');
  const [claims, setClaims] = useState([]);
  const [metrics, setMetrics] = useState(null);
  const [queueMode, setQueueMode] = useState('all');
  const [statusFilter, setStatusFilter] = useState('');
  const [decisionFilter, setDecisionFilter] = useState('');
  const [typeFilter, setTypeFilter] = useState('');
  const [ruleFilter, setRuleFilter] = useState('');
  const [networkFilter, setNetworkFilter] = useState('');
  const [search, setSearch] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [selectedClaimId, setSelectedClaimId] = useState(null);
  const [showUpload, setShowUpload] = useState(false);
  const [sidebarOpen, setSidebarOpen] = useState(false);

  const searchInputRef = useRef(null);
  const { sortState: qSort, toggleSort: toggleQSort } = useTableSort('updated_at', 'desc');

  useEffect(() => {
    document.documentElement.setAttribute('data-theme', theme);
    try { localStorage.setItem(THEME_KEY, theme); } catch { /* ignore */ }
  }, [theme]);

  useEffect(() => {
    function onKeyDown(e) {
      if (e.key !== '/' || selectedClaimId || topTab !== 'claims') return;
      const tag = (e.target?.tagName || '').toLowerCase();
      if (tag === 'input' || tag === 'textarea' || tag === 'select' || e.target?.isContentEditable) return;
      e.preventDefault();
      searchInputRef.current?.focus();
    }
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [selectedClaimId, topTab]);

  useEffect(() => {
    const onUnauthorized = () => { setUser(null); setSelectedClaimId(null); };
    window.addEventListener('starr:unauthorized', onUnauthorized);
    return () => window.removeEventListener('starr:unauthorized', onUnauthorized);
  }, []);

  const loadQueue = useCallback(async () => {
    if (!user) return;
    setLoading(true);
    setError('');
    try {
      const [items, turnaround] = await Promise.all([listClaims({}), getTurnaroundMetrics().catch(() => null)]);
      setClaims(Array.isArray(items) ? items : []);
      if (turnaround) setMetrics(turnaround);
    } catch (err) {
      setError(err.message);
    } finally {
      setLoading(false);
    }
  }, [user]);

  useEffect(() => {
    if (topTab === 'claims') loadQueue();
  }, [topTab, loadQueue]);

  const presetCounts = useMemo(() => {
    const needsAction = claims.filter((c) =>
      c.status === 'failed' ||
      c.decision === 'query' ||
      (Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0) ||
      ((c.effective_network_hospital ?? c.network_hospital) === null && c.status === 'ready')
    ).length;
    const daycare = claims.filter((c) => String(c.claim_type || '').toLowerCase() === 'daycare').length;
    const fraud = claims.filter((c) => Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0).length;
    return { all: claims.length, needsAction, daycare, fraud };
  }, [claims]);

  const availableRuleVersions = useMemo(() => {
    const s = new Set(claims.map((c) => c.rule_version).filter(Boolean));
    return Array.from(s).sort();
  }, [claims]);

  const visibleClaims = useMemo(() => {
    const q = search.trim().toLowerCase();
    const filtered = claims.filter((c) => {
      if (queueMode === 'needs_action') {
        const eff = c.effective_network_hospital ?? c.network_hospital;
        const needs = c.status === 'failed' || c.decision === 'query' || (Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0) || (eff === null && c.status === 'ready');
        if (!needs) return false;
      } else if (queueMode === 'daycare') {
        if (String(c.claim_type || '').toLowerCase() !== 'daycare') return false;
      } else if (queueMode === 'fraud') {
        if (!(Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0)) return false;
      }
      if (statusFilter && String(c.status || '').toLowerCase() !== statusFilter.toLowerCase()) return false;
      if (decisionFilter && String(c.decision || '').toLowerCase() !== decisionFilter.toLowerCase()) return false;
      if (typeFilter && String(c.claim_type || '').toLowerCase() !== typeFilter.toLowerCase()) return false;
      if (ruleFilter && String(c.rule_version || 'v1') !== ruleFilter) return false;
      if (networkFilter && networkLabel(c) !== networkFilter) return false;
      if (q) {
        const hay = [c.external_claim_id, c.policy_number, c.patient_name, c.hospital_name, c.primary_diagnosis].filter(Boolean).join(' ').toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    if (!qSort.key || qSort.dir === 'none') return filtered;
    const mult = qSort.dir === 'asc' ? 1 : -1;
    return [...filtered].sort((a, b) => {
      switch (qSort.key) {
        case 'billed_amount':
        case 'payable_amount':
          return (Number(a[qSort.key] ?? -Infinity) - Number(b[qSort.key] ?? -Infinity)) * mult;
        case 'external_claim_id':
        case 'decision':
        case 'claim_type':
        case 'rule_version':
          return String(a[qSort.key] || '').localeCompare(String(b[qSort.key] || '')) * mult;
        case 'updated_at':
          return (new Date(a.updated_at || a.created_at || 0).getTime() - new Date(b.updated_at || b.created_at || 0).getTime()) * mult;
        default:
          return 0;
      }
    });
  }, [claims, queueMode, statusFilter, decisionFilter, typeFilter, ruleFilter, networkFilter, search, qSort]);

  const activeChips = useMemo(() => {
    const chips = [];
    if (search.trim()) chips.push({ key: 'search', label: `Search: "${search.trim()}"`, clear: () => setSearch('') });
    if (statusFilter) chips.push({ key: 'status', label: `Status: ${statusFilter}`, clear: () => setStatusFilter('') });
    if (decisionFilter) chips.push({ key: 'decision', label: `Decision: ${decisionFilter}`, clear: () => setDecisionFilter('') });
    if (typeFilter) chips.push({ key: 'type', label: `Type: ${claimTypeLabel(typeFilter)}`, clear: () => setTypeFilter('') });
    if (ruleFilter) chips.push({ key: 'rule', label: `Rule: ${ruleFilter}`, clear: () => setRuleFilter('') });
    if (networkFilter) chips.push({ key: 'net', label: `Network: ${networkFilter}`, clear: () => setNetworkFilter('') });
    return chips;
  }, [search, statusFilter, decisionFilter, typeFilter, ruleFilter, networkFilter]);

  function clearAllFilters() {
    setSearch('');
    setStatusFilter('');
    setDecisionFilter('');
    setTypeFilter('');
    setRuleFilter('');
    setNetworkFilter('');
    setQueueMode('all');
  }

  function toggleTheme() { setTheme((p) => (p === 'dark' ? 'light' : 'dark')); }

  if (!user) return <LoginScreen onLoggedIn={(u) => setUser(u)} theme={theme} onToggleTheme={toggleTheme} />;

  const displayName = user.display_name || (user.email ? user.email.split('@')[0] : 'Officer');

  const navItems = [
    { key: 'all', label: 'All Claims', count: presetCounts.all, icon: 'M3 7h18M3 12h18M3 17h12', active: topTab === 'claims' && queueMode === 'all', onClick: () => { setTopTab('claims'); setQueueMode('all'); setSelectedClaimId(null); setSidebarOpen(false); } },
    { key: 'needs_action', label: 'Needs Action', count: presetCounts.needsAction, tone: 'amber', icon: 'M12 9v4m0 4h.01M10.3 3.9L1.8 18a2 2 0 0 0 1.7 3h17a2 2 0 0 0 1.7-3L13.7 3.9a2 2 0 0 0-3.4 0Z', active: topTab === 'claims' && queueMode === 'needs_action', onClick: () => { setTopTab('claims'); setQueueMode('needs_action'); setSelectedClaimId(null); setSidebarOpen(false); } },
    { key: 'daycare', label: 'Day-care (v2)', count: presetCounts.daycare, icon: 'M12 8v4l3 3m6-3a9 9 0 1 1-18 0 9 9 0 0 1 18 0Z', active: topTab === 'claims' && queueMode === 'daycare', onClick: () => { setTopTab('claims'); setQueueMode('daycare'); setSelectedClaimId(null); setSidebarOpen(false); } },
    { key: 'fraud', label: 'Fraud Flagged', count: presetCounts.fraud, tone: 'red', icon: 'M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10Z', active: topTab === 'claims' && queueMode === 'fraud', onClick: () => { setTopTab('claims'); setQueueMode('fraud'); setSelectedClaimId(null); setSidebarOpen(false); } },
  ];

  const pageTitle = topTab === 'evals'
    ? 'Evaluations & Accuracy'
    : selectedClaimId
      ? 'Claim Review'
      : queueMode === 'needs_action'
        ? 'Needs Action Queue'
        : queueMode === 'daycare'
          ? 'Day-care Claims (v2)'
          : queueMode === 'fraud'
            ? 'Fraud Flagged Claims'
            : 'Claims Dashboard';

  return (
    <div className="flex min-h-screen">
      {/* Mobile Sidebar Overlay */}
      {sidebarOpen && <div className="fixed inset-0 z-30 bg-black/40 lg:hidden" onClick={() => setSidebarOpen(false)} />}

      {/* Left Sidebar (Medical Admin Panel Style) */}
      <aside
        className={`sidebar-surface fixed inset-y-0 left-0 z-40 flex w-60 flex-col border-r transition-transform lg:sticky lg:top-0 lg:h-screen lg:translate-x-0 ${sidebarOpen ? 'translate-x-0' : '-translate-x-full'}`}
        style={{ borderColor: 'var(--border-subtle)' }}
      >
        <div className="flex h-16 items-center border-b px-4" style={{ borderColor: 'var(--border-subtle)' }}>
          <BrandMark className="h-11" />
        </div>

        <nav className="flex-1 overflow-y-auto px-3 py-4 space-y-5">
          <div>
            <div className="mb-1.5 px-2.5 text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-faint)' }}>
              Claims Queue
            </div>
            <div className="space-y-0.5">
              {navItems.map((item) => (
                <button
                  key={item.key}
                  type="button"
                  onClick={item.onClick}
                  className="flex w-full items-center justify-between rounded-lg px-2.5 py-2 text-[13px] font-medium cursor-pointer"
                  style={{
                    backgroundColor: item.active ? 'var(--accent-soft)' : 'transparent',
                    color: item.active ? 'var(--accent-text)' : 'var(--text-secondary)',
                  }}
                >
                  <span className="flex items-center gap-2.5">
                    <svg viewBox="0 0 24 24" className="h-4 w-4 shrink-0" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
                      <path d={item.icon} />
                    </svg>
                    {item.label}
                  </span>
                  <span
                    className="font-mono-num rounded-full px-1.5 py-0.5 text-[10px] font-semibold"
                    style={{
                      backgroundColor: item.active ? 'var(--accent)' : 'var(--bg-elevated)',
                      color: item.active ? '#FFFFFF' : item.tone === 'amber' && item.count > 0 ? 'var(--warning-text)' : item.tone === 'red' && item.count > 0 ? 'var(--danger-text)' : 'var(--text-muted)',
                    }}
                  >
                    {item.count}
                  </span>
                </button>
              ))}
            </div>
          </div>

          <div>
            <div className="mb-1.5 px-2.5 text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-faint)' }}>
              Analytics
            </div>
            <button
              type="button"
              onClick={() => { setTopTab('evals'); setSidebarOpen(false); }}
              className="flex w-full items-center gap-2.5 rounded-lg px-2.5 py-2 text-[13px] font-medium cursor-pointer"
              style={{
                backgroundColor: topTab === 'evals' ? 'var(--accent-soft)' : 'transparent',
                color: topTab === 'evals' ? 'var(--accent-text)' : 'var(--text-secondary)',
              }}
            >
              <svg viewBox="0 0 24 24" className="h-4 w-4 shrink-0" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round">
                <path d="M3 3v18h18M7 16v-5M12 16V8M17 16v-3" />
              </svg>
              Evals & Metrics
            </button>
          </div>

          <div className="px-2.5 pt-2">
            <div className="mb-2 text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-faint)' }}>
              Policy Guide
            </div>
            <div className="space-y-2 text-xs" style={{ color: 'var(--text-muted)' }}>
              <div className="flex items-center justify-between">
                <span>Day-care waiver</span>
                <InfoTooltip {...TOOLTIP_CONTENT.daycare} />
              </div>
              <div className="flex items-center justify-between">
                <span>Non-Network cap</span>
                <InfoTooltip {...TOOLTIP_CONTENT.nonNetwork} />
              </div>
              <div className="flex items-center justify-between">
                <span>Clause 4.2 / 5.1</span>
                <InfoTooltip {...TOOLTIP_CONTENT.clause42} />
              </div>
              <div className="flex items-center justify-between">
                <span>v1 vs v2 routing</span>
                <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} />
              </div>
            </div>
          </div>
        </nav>

        {/* User Profile Footer */}
        <div className="border-t p-3" style={{ borderColor: 'var(--border-subtle)' }}>
          <div className="flex items-center gap-2.5 px-1.5 py-1">
            <div
              className="flex h-8 w-8 shrink-0 items-center justify-center rounded-full text-xs font-semibold"
              style={{ backgroundColor: 'var(--accent-soft)', color: 'var(--accent-text)' }}
            >
              {getInitials(displayName)}
            </div>
            <div className="min-w-0 flex-1">
              <div className="truncate text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>{displayName}</div>
              <div className="truncate text-[11px] capitalize" style={{ color: 'var(--text-muted)' }}>{user.role}</div>
            </div>
          </div>
          <button
            onClick={() => { clearAuth(); setUser(null); setSelectedClaimId(null); }}
            className="btn-secondary mt-2 w-full py-1.5 text-xs"
          >
            Sign out
          </button>
        </div>
      </aside>

      {/* Main Content Area */}
      <div className="flex min-w-0 flex-1 flex-col">
        {/* Top Bar */}
        <header
          className="sticky top-0 z-20 flex h-16 items-center justify-between gap-3 border-b px-4 sm:px-6"
          style={{ backgroundColor: 'var(--bg-surface)', borderColor: 'var(--border-subtle)' }}
        >
          <div className="flex items-center gap-3 min-w-0">
            <button
              type="button"
              onClick={() => setSidebarOpen(true)}
              aria-label="Open menu"
              className="btn-secondary p-1.5 lg:hidden"
            >
              <svg viewBox="0 0 24 24" className="h-4 w-4" fill="none" stroke="currentColor" strokeWidth="2">
                <path d="M4 6h16M4 12h16M4 18h16" strokeLinecap="round" />
              </svg>
            </button>
            <div className="min-w-0">
              <h1 className="truncate text-base font-semibold" style={{ color: 'var(--text-primary)' }}>{pageTitle}</h1>
              <p className="hidden truncate text-[11px] sm:flex sm:items-center sm:gap-1.5" style={{ color: 'var(--text-muted)' }}>
                <span className="h-1.5 w-1.5 rounded-full" style={{ backgroundColor: 'var(--success)' }} />
                <span>{getGreeting()}, {displayName}</span>
                <span>·</span>
                <span className="capitalize">{user.role}</span>
              </p>
            </div>
          </div>

          <div className="flex items-center gap-2.5">
            {topTab === 'claims' && !selectedClaimId && (
              <div className="relative hidden md:block">
                <input
                  ref={searchInputRef}
                  type="text"
                  placeholder="Search claim ID, policy, patient… (/)"
                  value={search}
                  onChange={(e) => setSearch(e.target.value)}
                  className="field-input h-8 w-64 px-3 pr-7 text-xs"
                />
                {search && (
                  <button type="button" onClick={() => setSearch('')} className="absolute right-2 top-1/2 -translate-y-1/2 text-xs opacity-60 hover:opacity-100 cursor-pointer" style={{ color: 'var(--text-muted)' }}>
                    ✕
                  </button>
                )}
              </div>
            )}
            <ThemeToggle theme={theme} onToggle={toggleTheme} />
            <button onClick={() => setShowUpload(true)} className="btn-primary h-8 px-3 text-xs whitespace-nowrap">
              + Upload Claim
            </button>
          </div>
        </header>

        {/* Page Body */}
        <main className="flex-1 p-4 sm:p-6">
          {topTab === 'evals' ? (
            <EvalsView />
          ) : selectedClaimId ? (
            <ClaimDetailView claimId={selectedClaimId} onBack={() => { setSelectedClaimId(null); loadQueue(); }} />
          ) : (
            <div className="space-y-5">
              {/* KPI Stat Cards */}
              <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 xl:grid-cols-6">
                {[
                  { label: 'Avg AI TAT', value: metrics ? fmtMs(metrics.avg_ai_processing_ms) : '—', tooltip: TOOLTIP_CONTENT.avgAiTat },
                  { label: 'P95 AI TAT', value: metrics ? fmtMs(metrics.p95_ai_processing_ms) : '—', tooltip: TOOLTIP_CONTENT.p95AiTat },
                  { label: 'Avg Review TAT', value: metrics && metrics.reviewed_claims > 0 ? fmtMs(metrics.avg_officer_review_ms) : '—', tooltip: TOOLTIP_CONTENT.avgReviewTat },
                  { label: 'STP Rate', value: metrics ? `${metrics.stp_rate_pct}%` : '—', tooltip: TOOLTIP_CONTENT.stpRate, color: 'var(--success-text)' },
                  { label: 'Override Rate', value: metrics ? `${metrics.override_rate_pct}%` : '—', tooltip: TOOLTIP_CONTENT.overrideRate, color: 'var(--warning-text)' },
                  { label: 'Avg ₹/Claim', value: metrics ? fmtInrCost(metrics.avg_cost_inr_per_claim) : '—', tooltip: TOOLTIP_CONTENT.avgCost },
                ].map((kpi) => (
                  <div key={kpi.label} className="panel p-4">
                    <div className="flex items-center text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>
                      <span className="truncate">{kpi.label}</span>
                      <InfoTooltip {...kpi.tooltip} />
                    </div>
                    {loading && !metrics ? (
                      <div className="skeleton-shimmer mt-2 h-6 w-16" />
                    ) : (
                      <div className="font-mono-num mt-1.5 text-lg font-semibold leading-none" style={{ color: kpi.color || 'var(--text-primary)' }}>
                        {kpi.value}
                      </div>
                    )}
                  </div>
                ))}
              </div>

              {/* 8/4 Visual Analytics Grid */}
              <div className="grid grid-cols-1 gap-4 xl:grid-cols-12">
                <div className="xl:col-span-8">
                  <ClaimsOverviewBarChart claims={visibleClaims} />
                </div>
                <div className="xl:col-span-4">
                  <DecisionDonutChart claims={visibleClaims} />
                </div>
              </div>

              {error && (
                <div className="rounded-lg border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
                  {error}
                </div>
              )}

              {/* Claims Queue Table Card */}
              <div className="panel overflow-hidden">
                <div className="space-y-3 border-b p-4" style={{ borderColor: 'var(--border-subtle)' }}>
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div className="flex items-center gap-2">
                      <h2 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Recent Claims</h2>
                      <span className="font-mono-num text-xs" style={{ color: 'var(--text-muted)' }}>
                        Showing {visibleClaims.length} of {claims.length}
                      </span>
                    </div>
                    <button onClick={loadQueue} className="btn-secondary px-3 py-1 text-xs">Refresh</button>
                  </div>

                  {/* Mobile search + Column Filters */}
                  <div className="flex flex-wrap items-center gap-2">
                    <input
                      type="text"
                      placeholder="Search claims…"
                      value={search}
                      onChange={(e) => setSearch(e.target.value)}
                      className="field-input w-full px-3 py-1.5 text-xs md:hidden"
                    />
                    <select value={statusFilter} onChange={(e) => setStatusFilter(e.target.value)} className="field-input px-2.5 py-1.5 text-xs">
                      <option value="">Status: All</option>
                      <option value="queued">queued</option>
                      <option value="processing">processing</option>
                      <option value="ready">ready</option>
                      <option value="failed">failed</option>
                    </select>
                    <select value={decisionFilter} onChange={(e) => setDecisionFilter(e.target.value)} className="field-input px-2.5 py-1.5 text-xs">
                      <option value="">Decision: All</option>
                      <option value="approve">approve</option>
                      <option value="partial">partial</option>
                      <option value="reject">reject</option>
                      <option value="query">query</option>
                    </select>
                    <select value={typeFilter} onChange={(e) => setTypeFilter(e.target.value)} className="field-input px-2.5 py-1.5 text-xs">
                      <option value="">Type: All</option>
                      <option value="inpatient">Inpatient</option>
                      <option value="daycare">Day-care</option>
                    </select>
                    <select value={ruleFilter} onChange={(e) => setRuleFilter(e.target.value)} className="field-input px-2.5 py-1.5 text-xs">
                      <option value="">Rule: All</option>
                      {availableRuleVersions.map((rv) => <option key={rv} value={rv}>{rv}</option>)}
                    </select>
                    <select value={networkFilter} onChange={(e) => setNetworkFilter(e.target.value)} className="field-input px-2.5 py-1.5 text-xs">
                      <option value="">Network: All</option>
                      <option value="Network">Network</option>
                      <option value="Non-Network">Non-Network</option>
                      <option value="Unknown">Unknown</option>
                    </select>
                    {(activeChips.length > 0 || queueMode !== 'all') && (
                      <button type="button" onClick={clearAllFilters} className="ml-auto text-xs font-medium hover:underline cursor-pointer" style={{ color: 'var(--danger-text)' }}>
                        Clear all filters
                      </button>
                    )}
                  </div>

                  {activeChips.length > 0 && (
                    <div className="flex flex-wrap gap-1.5">
                      {activeChips.map((chip) => (
                        <button
                          key={chip.key}
                          type="button"
                          onClick={chip.clear}
                          className="inline-flex items-center gap-1.5 rounded-md border px-2 py-0.5 text-[11px] font-medium cursor-pointer"
                          style={{ backgroundColor: 'var(--accent-soft)', borderColor: 'var(--accent-border)', color: 'var(--accent-text)' }}
                        >
                          {chip.label} <span>✕</span>
                        </button>
                      ))}
                    </div>
                  )}
                </div>

                <div className="overflow-x-auto">
                  <table className="min-w-full text-sm">
                    <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                      <tr>
                        <SortableTh label="Claim ID" sortKey="external_claim_id" sortState={qSort} onSort={toggleQSort} />
                        <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Policy</th>
                        <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Patient</th>
                        <SortableTh label="Type" sortKey="claim_type" sortState={qSort} onSort={toggleQSort} />
                        <SortableTh label="Rule" sortKey="rule_version" sortState={qSort} onSort={toggleQSort} />
                        <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Network</th>
                        <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Status</th>
                        <SortableTh label="Decision" sortKey="decision" sortState={qSort} onSort={toggleQSort} />
                        <SortableTh label="Billed ₹" sortKey="billed_amount" sortState={qSort} onSort={toggleQSort} align="right" />
                        <SortableTh label="Payable ₹" sortKey="payable_amount" sortState={qSort} onSort={toggleQSort} align="right" />
                        <SortableTh label="Date" sortKey="updated_at" sortState={qSort} onSort={toggleQSort} />
                        <th className="px-4 py-2.5 text-left text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Flags</th>
                      </tr>
                    </thead>
                    <tbody>
                      {loading && visibleClaims.length === 0 ? (
                        <TableSkeleton rows={6} cols={12} />
                      ) : visibleClaims.length === 0 ? (
                        <tr>
                          <td colSpan={12} className="px-4 py-10 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
                            No claims match your filters.{' '}
                            <button type="button" onClick={clearAllFilters} className="font-medium underline cursor-pointer" style={{ color: 'var(--accent-text)' }}>
                              Clear all filters
                            </button>
                          </td>
                        </tr>
                      ) : (
                        visibleClaims.map((c) => {
                          const isDc = String(c.claim_type || '').toLowerCase() === 'daycare';
                          const rv = c.rule_version || 'v1';
                          const netLbl = networkLabel(c);
                          return (
                            <tr
                              key={c.id}
                              onClick={() => setSelectedClaimId(c.id)}
                              className="cursor-pointer"
                              style={{ borderBottom: '1px solid var(--border-subtle)' }}
                              onMouseEnter={(e) => { e.currentTarget.style.backgroundColor = 'var(--bg-hover)'; }}
                              onMouseLeave={(e) => { e.currentTarget.style.backgroundColor = 'transparent'; }}
                            >
                              <td className="font-mono-num px-4 py-3 text-xs font-medium whitespace-nowrap" style={{ color: 'var(--accent-text)' }}>
                                <span className="inline-flex items-center gap-1">{c.external_claim_id}<CopyButton value={c.external_claim_id} label="Copy Claim ID" /></span>
                              </td>
                              <td className="font-mono-num px-4 py-3 text-xs whitespace-nowrap" style={{ color: 'var(--text-secondary)' }}>
                                <span className="inline-flex items-center gap-1">{c.policy_number}<CopyButton value={c.policy_number} label="Copy Policy #" /></span>
                              </td>
                              <td className="px-4 py-3 text-xs font-medium" style={{ color: 'var(--text-primary)' }}>
                                <div className="max-w-[155px] truncate">{c.patient_name || '—'}</div>
                              </td>
                              <td className="px-4 py-3"><Badge tone={isDc ? 'violet' : 'slate'}>{claimTypeLabel(c.claim_type)}</Badge></td>
                              <td className="px-4 py-3"><Badge tone={rv === 'v2' ? 'teal' : 'slate'}>{rv}</Badge></td>
                              <td className="px-4 py-3"><Badge dot tone={networkTone(netLbl)}>{netLbl}</Badge></td>
                              <td className="px-4 py-3"><Badge dot tone={c.status === 'ready' ? 'green' : c.status === 'failed' ? 'red' : 'blue'}>{c.status}</Badge></td>
                              <td className="px-4 py-3">{c.decision ? <Badge dot tone={decisionTone(c.decision)}>{c.decision}</Badge> : <span style={{ color: 'var(--text-faint)' }}>—</span>}</td>
                              <td className="font-mono-num px-4 py-3 text-right text-xs whitespace-nowrap" style={{ color: 'var(--text-secondary)' }}>{fmtMoney(c.billed_amount)}</td>
                              <td className="font-mono-num px-4 py-3 text-right text-xs font-semibold whitespace-nowrap" style={{ color: 'var(--text-primary)' }}>{fmtMoney(c.payable_amount)}</td>
                              <td className="px-4 py-3 text-[11px] whitespace-nowrap" style={{ color: 'var(--text-muted)' }}>
                                {c.updated_at || c.created_at ? new Date(c.updated_at || c.created_at).toLocaleDateString('en-IN', { day: '2-digit', month: 'short' }) : '—'}
                              </td>
                              <td className="px-4 py-3">
                                <div className="flex flex-wrap gap-1">
                                  {c.fraud_flags?.length ? c.fraud_flags.map((f) => <Badge key={f} dot tone="red">{f}</Badge>) : <span style={{ color: 'var(--text-faint)' }}>—</span>}
                                </div>
                              </td>
                            </tr>
                          );
                        })
                      )}
                    </tbody>
                  </table>
                </div>
              </div>
            </div>
          )}
        </main>
      </div>

      {showUpload && (
        <UploadClaimModal
          onClose={() => setShowUpload(false)}
          onUploaded={() => { setShowUpload(false); loadQueue(); }}
        />
      )}
    </div>
  );
}
