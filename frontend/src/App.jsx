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
  DecisionDonutChart,
  EvalTrendChart,
  FinancialExposureChart,
  PayableBreakdownBar,
  PortfolioSignalsChart,
  StageLatencyChart,
} from './components/MiniCharts.jsx';

const THEME_KEY = 'starr_theme';

function getInitialTheme() {
  try {
    const saved = localStorage.getItem(THEME_KEY);
    return saved === 'light' || saved === 'dark' ? saved : 'dark';
  } catch {
    return 'dark';
  }
}

function getGreeting() {
  const hr = new Date().getHours();
  if (hr < 12) return 'Good morning';
  if (hr < 17) return 'Good afternoon';
  return 'Good evening';
}

function Badge({ children, tone = 'slate', dot = false, className = '' }) {
  const toneStyles = {
    slate: { bg: 'var(--slate-soft)', color: 'var(--slate-text)', border: 'var(--slate-border)', dot: 'var(--text-muted)' },
    green: { bg: 'var(--success-soft)', color: 'var(--success-text)', border: 'var(--success-border)', dot: 'var(--success)' },
    amber: { bg: 'var(--warning-soft)', color: 'var(--warning-text)', border: 'var(--warning-border)', dot: 'var(--warning)' },
    red: { bg: 'var(--danger-soft)', color: 'var(--danger-text)', border: 'var(--danger-border)', dot: 'var(--danger)' },
    blue: { bg: 'var(--info-soft)', color: 'var(--info-text)', border: 'var(--info-border)', dot: 'var(--info)' },
    violet: { bg: 'var(--accent-soft)', color: 'var(--accent-text)', border: 'var(--accent-border)', dot: 'var(--accent)' },
  };
  const s = toneStyles[tone] || toneStyles.slate;
  return (
    <span
      className={`inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-[11px] font-semibold leading-tight whitespace-nowrap ${className}`}
      style={{ backgroundColor: s.bg, color: s.color, borderColor: s.border }}
    >
      {dot && <span className="h-1.5 w-1.5 shrink-0 rounded-full" style={{ backgroundColor: s.dot }} />}
      {children}
    </span>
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
      // Fallback ignored cleanly
    }
  }
  return (
    <button
      type="button"
      onClick={handleCopy}
      title={copied ? 'Copied!' : `${label}: ${value}`}
      aria-label={`${label} ${value}`}
      className="inline-flex h-5 w-5 shrink-0 items-center justify-center rounded opacity-60 hover:opacity-100"
      style={{
        color: copied ? 'var(--success-text)' : 'var(--text-muted)',
        backgroundColor: copied ? 'var(--success-soft)' : 'transparent',
      }}
    >
      {copied ? (
        <svg viewBox="0 0 16 16" className="h-3 w-3" fill="none" stroke="currentColor" strokeWidth="2.2">
          <path d="M3.5 8.5L6.5 11.5L12.5 4.5" strokeLinecap="round" strokeLinejoin="round" />
        </svg>
      ) : (
        <svg viewBox="0 0 16 16" className="h-3 w-3" fill="none" stroke="currentColor" strokeWidth="1.6">
          <rect x="5.5" y="5.5" width="7" height="7" rx="1.5" />
          <path d="M10.5 5.5V4A1.5 1.5 0 0 0 9 2.5H4A1.5 1.5 0 0 0 2.5 4V9A1.5 1.5 0 0 0 4 10.5H5.5" />
        </svg>
      )}
    </button>
  );
}

function SortIcon({ active, dir }) {
  if (!active || !dir) {
    return (
      <span className="ml-1 inline-flex flex-col leading-none opacity-35 text-[8px]" aria-hidden="true">
        ▲▼
      </span>
    );
  }
  return (
    <span className="ml-1 inline-block text-[10px]" style={{ color: 'var(--accent-text)' }} aria-hidden="true">
      {dir === 'asc' ? '▲' : '▼'}
    </span>
  );
}

function SortableTh({ label, sortKey, sortState, onSort, align = 'left', tooltip }) {
  const active = sortState.key === sortKey && sortState.dir !== 'none';
  return (
    <th
      className={`px-3.5 py-2.5 select-none whitespace-nowrap ${align === 'right' ? 'text-right' : align === 'center' ? 'text-center' : 'text-left'}`}
      style={{ color: active ? 'var(--text-primary)' : 'var(--text-muted)' }}
    >
      <span className={`inline-flex items-center gap-0.5 ${align === 'right' ? 'justify-end' : ''}`}>
        <button
          type="button"
          onClick={() => onSort(sortKey)}
          className="inline-flex items-center font-semibold uppercase tracking-wider text-[10px] hover:opacity-100 cursor-pointer"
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
  return { sortState, toggleSort, setSortState };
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
      className="btn-secondary inline-flex items-center gap-1.5 px-2.5 py-1.5 text-xs"
    >
      {isDark ? (
        <>
          <svg viewBox="0 0 20 20" className="h-3.5 w-3.5" fill="currentColor" style={{ color: 'var(--warning-text)' }}>
            <path d="M10 3a1 1 0 0 1 1 1v1a1 1 0 1 1-2 0V4a1 1 0 0 1 1-1Zm4.95 2.05a1 1 0 0 1 0 1.414l-.707.707a1 1 0 0 1-1.414-1.414l.707-.707a1 1 0 0 1 1.414 0ZM17 10a1 1 0 0 1-1 1h-1a1 1 0 1 1 0-2h1a1 1 0 0 1 1 1Zm-2.05 4.95a1 1 0 0 1-1.414 0l-.707-.707a1 1 0 1 1 1.414-1.414l.707.707a1 1 0 0 1 0 1.414ZM10 15a1 1 0 0 1 1 1v1a1 1 0 1 1-2 0v-1a1 1 0 0 1 1-1Zm-4.95-.05a1 1 0 0 1 0-1.414l.707-.707a1 1 0 0 1 1.414 1.414l-.707.707a1 1 0 0 1-1.414 0ZM5 10a1 1 0 0 1-1 1H3a1 1 0 1 1 0-2h1a1 1 0 0 1 1 1Zm.05-4.95a1 1 0 0 1 1.414 0l.707.707a1 1 0 1 1-1.414 1.414l-.707-.707a1 1 0 0 1 0-1.414ZM10 6.5a3.5 3.5 0 1 0 0 7 3.5 3.5 0 0 0 0-7Z" />
          </svg>
          <span className="hidden sm:inline">Light</span>
        </>
      ) : (
        <>
          <svg viewBox="0 0 20 20" className="h-3.5 w-3.5" fill="currentColor" style={{ color: 'var(--accent)' }}>
            <path d="M17.293 13.293A8 8 0 0 1 6.707 2.707a8.001 8.001 0 1 0 10.586 10.586Z" />
          </svg>
          <span className="hidden sm:inline">Dark</span>
        </>
      )}
    </button>
  );
}

function TableSkeleton({ rows = 6, cols = 8 }) {
  return (
    <>
      {Array.from({ length: rows }).map((_, rIdx) => (
        <tr key={`skel-${rIdx}`}>
          {Array.from({ length: cols }).map((__, cIdx) => (
            <td key={`skel-${rIdx}-${cIdx}`} className="px-3.5 py-3">
              <div className="skeleton-shimmer h-3.5" style={{ width: `${55 + ((rIdx * 13 + cIdx * 17) % 40)}%` }} />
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
    <div className="relative flex min-h-screen items-center justify-center p-4" style={{ backgroundColor: 'var(--bg-canvas)' }}>
      <div className="absolute right-5 top-5">
        <ThemeToggle theme={theme} onToggle={onToggleTheme} />
      </div>
      <div
        className="pointer-events-none fixed inset-0 opacity-35"
        style={{
          background:
            'radial-gradient(600px circle at 50% 18%, rgba(124,58,237,0.22), transparent 65%)',
        }}
      />
      <div className="card-surface relative w-full max-w-sm p-7">
        <div className="flex items-center gap-2.5">
          <div
            className="flex h-9 w-9 items-center justify-center rounded-xl text-sm font-extrabold text-white"
            style={{ background: 'linear-gradient(135deg, #7C3AED, #4F46E5)' }}
          >
            SD
          </div>
          <div>
            <h1 className="text-lg font-bold leading-tight" style={{ color: 'var(--text-primary)' }}>
              StarrDrishti
            </h1>
            <p className="text-[11px] font-medium" style={{ color: 'var(--accent-text)' }}>
              AI Claims Adjudication Workbench
            </p>
          </div>
        </div>
        <p className="mt-4 text-xs leading-relaxed" style={{ color: 'var(--text-muted)' }}>
          Sign in with your officer credentials to review extracted bills, verify policy deductions, and approve payouts.
        </p>
        <form onSubmit={handleSubmit} className="mt-5 space-y-4">
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Email</label>
            <input
              type="email"
              required
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              className="input-themed mt-1.5 w-full px-3 py-2 text-sm"
              placeholder="officer@starr.local"
            />
          </div>
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Password</label>
            <input
              type="password"
              required
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              className="input-themed mt-1.5 w-full px-3 py-2 text-sm"
              placeholder="••••••••"
            />
          </div>
          {error && (
            <p
              className="rounded-lg border px-3 py-2 text-xs"
              style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}
            >
              {error}
            </p>
          )}
          <button type="submit" disabled={busy} className="btn-primary w-full px-4 py-2.5 text-sm">
            {busy ? 'Signing in…' : 'Sign in to Workbench'}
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
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-4 backdrop-blur-xs">
      <div className="card-surface w-full max-w-md p-6">
        <div className="mb-4 flex items-center justify-between">
          <div>
            <h3 className="text-base font-bold" style={{ color: 'var(--text-primary)' }}>Upload New Claim</h3>
            <p className="text-[11px]" style={{ color: 'var(--text-muted)' }}>Supports multi-page PDF, JPG, and PNG bills.</p>
          </div>
          <button
            onClick={onClose}
            aria-label="Close modal"
            className="rounded-lg px-2 py-1 text-sm hover:opacity-80"
            style={{ color: 'var(--text-muted)' }}
          >
            ✕
          </button>
        </div>
        <form onSubmit={handleSubmit} className="space-y-3.5 text-sm">
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Policy Number *</label>
            <input
              required
              value={policyNumber}
              onChange={(e) => setPolicyNumber(e.target.value)}
              placeholder="POL-001"
              className="input-themed font-mono-num mt-1 w-full px-3 py-2 text-sm"
            />
          </div>
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>External Claim ID (optional)</label>
            <input
              value={externalClaimId}
              onChange={(e) => setExternalClaimId(e.target.value)}
              placeholder="Auto-generated if blank"
              className="input-themed font-mono-num mt-1 w-full px-3 py-2 text-sm"
            />
          </div>
          <div className="grid grid-cols-2 gap-3">
            <div>
              <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Claim Type</label>
              <select
                value={claimType}
                onChange={(e) => setClaimType(e.target.value)}
                className="input-themed mt-1 w-full px-3 py-2 text-sm"
              >
                <option value="inpatient">inpatient</option>
                <option value="daycare">daycare</option>
                <option value="cataract">cataract</option>
                <option value="accident">accident</option>
              </select>
            </div>
            <div className="flex items-end pb-2">
              <label className="flex items-center gap-2 text-xs cursor-pointer" style={{ color: 'var(--text-secondary)' }}>
                <input
                  type="checkbox"
                  checked={networkHospital}
                  onChange={(e) => setNetworkHospital(e.target.checked)}
                  className="accent-violet-600"
                />
                Network hospital
              </label>
            </div>
          </div>
          <div>
            <label className="block text-xs font-medium" style={{ color: 'var(--text-secondary)' }}>Documents (PDF / JPG / PNG) *</label>
            <input
              type="file"
              multiple
              accept=".pdf,.jpg,.jpeg,.png"
              onChange={(e) => setFiles(Array.from(e.target.files || []))}
              className="input-themed mt-1 w-full px-2.5 py-2 text-xs file:mr-3 file:rounded-md file:border-0 file:px-2.5 file:py-1 file:text-xs file:font-semibold"
            />
          </div>
          {error && (
            <div
              className="rounded-lg border px-3 py-2 text-xs"
              style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}
            >
              {error}
            </div>
          )}
          <div className="flex justify-end gap-2 pt-2">
            <button type="button" onClick={onClose} className="btn-secondary px-3.5 py-1.5 text-sm">
              Cancel
            </button>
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

  // Client-side filters & sorting for runs & per-claim table
  const [runRuleFilter, setRunRuleFilter] = useState('');
  const [passFailFilter, setPassFailFilter] = useState('all'); // 'all' | 'pass' | 'fail'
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

  useEffect(() => {
    loadRuns();
  }, [loadRuns]);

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
      setMsg(persist ? 'Gold-set evaluation completed and claim updates persisted.' : 'Gold-set dry-run evaluation completed.');
      await loadRuns();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  async function handleRun(e) {
    e.preventDefault();
    await triggerEval(false);
  }

  const ruleVersionOptions = useMemo(() => {
    const set = new Set();
    for (const r of runs) {
      if (r.rule_version) set.add(r.rule_version);
    }
    return Array.from(set).sort();
  }, [runs]);

  const filteredRuns = useMemo(() => {
    if (!runRuleFilter) return runs;
    return runs.filter((r) => String(r.rule_version || '') === runRuleFilter);
  }, [runs, runRuleFilter]);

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
      const av = Number(a[evalSort.key] ?? -Infinity);
      const bv = Number(b[evalSort.key] ?? -Infinity);
      return (av - bv) * mult;
    });
  }, [selectedRun, passFailFilter, evalSort]);

  return (
    <div className="space-y-4">
      {/* Eval runner form */}
      <form onSubmit={handleRun} className="card-surface flex flex-wrap items-end gap-3 p-4">
        <div>
          <label className="block text-[11px] font-semibold uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>Dataset</label>
          <select
            value={dataset}
            onChange={(e) => setDataset(e.target.value)}
            className="input-themed mt-1 w-40 px-3 py-1.5 text-sm"
          >
            <option value="gold_set_20">gold_set_20</option>
            <option value="m7_eval_set">m7_eval_set</option>
          </select>
        </div>
        <div>
          <label className="flex items-center text-[11px] font-semibold uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>
            Rule Mode
            <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} />
          </label>
          <select
            value={ruleMode}
            onChange={(e) => setRuleMode(e.target.value)}
            className="input-themed mt-1 w-52 px-3 py-1.5 text-sm"
          >
            <option value="auto">Auto (date-routed)</option>
            <option value="v1">Force v1 (Before baseline)</option>
          </select>
        </div>
        <div className="min-w-[200px] flex-1">
          <label className="block text-[11px] font-semibold uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>Notes</label>
          <input
            value={notes}
            onChange={(e) => setNotes(e.target.value)}
            placeholder="Optional run notes..."
            className="input-themed mt-1 w-full px-3 py-1.5 text-sm"
          />
        </div>
        <button type="submit" disabled={busy} className="btn-accent-outline px-4 py-1.5 text-sm">
          {busy ? 'Running…' : 'Run Dry-Run Eval'}
        </button>
        <button type="button" disabled={busy} onClick={() => triggerEval(true)} className="btn-primary px-4 py-1.5 text-sm">
          {busy ? 'Running…' : 'Run Eval & Persist'}
        </button>
        <button type="button" onClick={loadRuns} className="btn-secondary px-3 py-1.5 text-sm">
          Refresh
        </button>
      </form>

      {error && (
        <div className="rounded-xl border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
          {error}
        </div>
      )}
      {msg && (
        <div className="rounded-xl border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--success-soft)', borderColor: 'var(--success-border)', color: 'var(--success-text)' }}>
          {msg}
        </div>
      )}

      {/* Visual Eval Trend Chart */}
      <EvalTrendChart runs={runs} />

      {/* Eval Runs Table */}
      <div className="card-surface overflow-hidden">
        <div className="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-3" style={{ borderColor: 'var(--border-subtle)' }}>
          <div className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
            Evaluation Runs ({filteredRuns.length} of {runs.length})
          </div>
          <div className="flex items-center gap-2 text-xs">
            <span style={{ color: 'var(--text-muted)' }}>Rule Version:</span>
            <select
              value={runRuleFilter}
              onChange={(e) => setRunRuleFilter(e.target.value)}
              className="input-themed px-2.5 py-1 text-xs"
            >
              <option value="">All versions</option>
              {ruleVersionOptions.map((rv) => (
                <option key={rv} value={rv}>{rv}</option>
              ))}
            </select>
          </div>
        </div>
        <div className="overflow-x-auto">
          <table className="min-w-full text-sm">
            <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
              <tr className="text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>
                <th className="px-4 py-2.5">
                  <span className="inline-flex items-center">Rule <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} /></span>
                </th>
                <th className="px-4 py-2.5">Model</th>
                <th className="px-4 py-2.5 text-right">Claims</th>
                <th className="px-4 py-2.5 text-right">
                  <span className="inline-flex items-center">Field F1 <InfoTooltip {...TOOLTIP_CONTENT.fieldF1} /></span>
                </th>
                <th className="px-4 py-2.5 text-right">
                  <span className="inline-flex items-center">Payable MAE <InfoTooltip {...TOOLTIP_CONTENT.payableMae} /></span>
                </th>
                <th className="px-4 py-2.5 text-right">
                  <span className="inline-flex items-center">Exact % <InfoTooltip {...TOOLTIP_CONTENT.exactMatch} /></span>
                </th>
                <th className="px-4 py-2.5 text-right">
                  <span className="inline-flex items-center">Decision Acc <InfoTooltip {...TOOLTIP_CONTENT.decisionAccuracy} /></span>
                </th>
                <th className="px-4 py-2.5 text-right">
                  <span className="inline-flex items-center">Avg ₹/Claim <InfoTooltip {...TOOLTIP_CONTENT.evalCost} /></span>
                </th>
                <th className="px-4 py-2.5">Created</th>
              </tr>
            </thead>
            <tbody>
              {loading && runs.length === 0 ? (
                <TableSkeleton rows={3} cols={9} />
              ) : filteredRuns.length === 0 ? (
                <tr>
                  <td colSpan={9} className="px-4 py-8 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
                    No eval runs match the current filter.
                  </td>
                </tr>
              ) : (
                filteredRuns.map((r) => {
                  const isSel = selectedRun?.id === r.id;
                  return (
                    <tr
                      key={r.id || r.created_at}
                      onClick={() => setSelectedRunId(r.id)}
                      className="cursor-pointer transition-colors"
                      style={{
                        borderBottom: '1px solid var(--border-subtle)',
                        backgroundColor: isSel ? 'var(--accent-soft)' : 'transparent',
                      }}
                    >
                      <td className="px-4 py-2.5">
                        <Badge tone={String(r.rule_version || '').includes('v2') ? 'violet' : 'blue'}>{r.rule_version}</Badge>
                      </td>
                      <td className="font-mono-num px-4 py-2.5 text-xs" style={{ color: 'var(--text-secondary)' }}>{r.model_name || '—'}</td>
                      <td className="font-mono-num px-4 py-2.5 text-right">{r.claim_count ?? '—'}</td>
                      <td className="font-mono-num px-4 py-2.5 text-right">{r.field_f1 ?? '—'}</td>
                      <td className="font-mono-num px-4 py-2.5 text-right">{fmtMoney(r.payable_mae)}</td>
                      <td className="font-mono-num px-4 py-2.5 text-right" style={{ color: 'var(--warning-text)' }}>
                        {r.exact_match_pct != null ? `${r.exact_match_pct}%` : '—'}
                      </td>
                      <td className="font-mono-num px-4 py-2.5 text-right font-semibold" style={{ color: 'var(--success-text)' }}>
                        {r.decision_accuracy ?? '—'}
                      </td>
                      <td className="font-mono-num px-4 py-2.5 text-right">{fmtInrCost(r.avg_cost_inr)}</td>
                      <td className="px-4 py-2.5 text-xs" style={{ color: 'var(--text-muted)' }}>
                        {r.created_at ? new Date(r.created_at).toLocaleString() : '—'}
                      </td>
                    </tr>
                  );
                })
              )}
            </tbody>
          </table>
        </div>
      </div>

      {/* Cost & Latency Breakdown */}
      {selectedRun && (
        <div className="card-surface p-4">
          <div className="mb-3 flex items-center gap-1 text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
            <span>Cost & Latency per Step — {selectedRun.rule_version}</span>
            <InfoTooltip {...TOOLTIP_CONTENT.latencyPerStep} />
          </div>
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
            <div className="card-elevated p-3">
              <div className="flex items-center text-[11px]" style={{ color: 'var(--text-muted)' }}>
                Avg ₹/Claim <InfoTooltip {...TOOLTIP_CONTENT.evalCost} />
              </div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--text-primary)' }}>
                {fmtInrCost(selectedRun.avg_cost_inr)}
              </div>
            </div>
            <div className="card-elevated p-3">
              <div className="text-[11px]" style={{ color: 'var(--text-muted)' }}>Total Run Cost</div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--text-primary)' }}>
                {fmtInrCost(selectedRun.total_cost_inr)}
              </div>
            </div>
            <div className="card-elevated p-3">
              <div className="flex items-center text-[11px]" style={{ color: 'var(--text-muted)' }}>
                P95 Total Latency <InfoTooltip {...TOOLTIP_CONTENT.p95AiTat} />
              </div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--accent-text)' }}>
                {fmtMs(selectedRun.p95_total_ms)}
              </div>
            </div>
            <div className="card-elevated p-3">
              <div className="text-[11px]" style={{ color: 'var(--text-muted)' }}>Evaluated Claims</div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--text-primary)' }}>
                {selectedRun.claim_count ?? 0}
              </div>
            </div>
          </div>
          <StageLatencyChart timings={selectedRun.avg_stage_timings_ms} />
        </div>
      )}

      {/* Per-Claim Results Table */}
      {selectedRun && (
        <div className="card-surface overflow-hidden">
          <div className="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-3" style={{ borderColor: 'var(--border-subtle)' }}>
            <div className="text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
              Per-Claim Breakdown — {selectedRun.rule_version} ({filteredPerClaimResults.length} of {(selectedRun.per_claim_results || []).length})
            </div>
            <div className="flex items-center gap-1.5 text-xs">
              {[
                ['all', 'All'],
                ['pass', 'Exact Pass'],
                ['fail', 'Diff / Fail'],
              ].map(([key, label]) => (
                <button
                  key={key}
                  type="button"
                  onClick={() => setPassFailFilter(key)}
                  className="rounded-lg px-2.5 py-1 font-medium cursor-pointer"
                  style={{
                    backgroundColor: passFailFilter === key ? 'var(--accent)' : 'var(--bg-elevated)',
                    color: passFailFilter === key ? '#FFFFFF' : 'var(--text-secondary)',
                  }}
                >
                  {label}
                </button>
              ))}
            </div>
          </div>
          <div className="overflow-x-auto">
            <table className="min-w-full text-xs">
              <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                <tr>
                  <SortableTh label="Claim ID" sortKey="claim_id" sortState={evalSort} onSort={toggleEvalSort} />
                  <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Expected</th>
                  <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Actual</th>
                  <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Match</th>
                  <SortableTh label="Expected ₹" sortKey="expected_payable" sortState={evalSort} onSort={toggleEvalSort} align="right" />
                  <SortableTh label="Actual ₹" sortKey="actual_payable" sortState={evalSort} onSort={toggleEvalSort} align="right" />
                  <SortableTh label="Diff ₹" sortKey="abs_error" sortState={evalSort} onSort={toggleEvalSort} align="right" />
                  <th className="px-3.5 py-2.5 text-center text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Exact</th>
                  <th className="px-3.5 py-2.5 text-right text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Fields</th>
                </tr>
              </thead>
              <tbody>
                {filteredPerClaimResults.length === 0 ? (
                  <tr>
                    <td colSpan={9} className="px-4 py-6 text-center" style={{ color: 'var(--text-muted)' }}>
                      No per-claim results match this filter.
                    </td>
                  </tr>
                ) : (
                  filteredPerClaimResults.map((c) => (
                    <tr
                      key={c.claim_id}
                      style={{
                        borderBottom: '1px solid var(--border-subtle)',
                        backgroundColor: c.exact_match ? 'transparent' : 'var(--danger-soft)',
                      }}
                    >
                      <td className="font-mono-num px-3.5 py-2.5 font-semibold" style={{ color: 'var(--text-primary)' }}>
                        <span className="inline-flex items-center gap-1">
                          {c.claim_id}
                          <CopyButton value={c.claim_id} label="Copy Claim ID" />
                        </span>
                      </td>
                      <td className="px-3.5 py-2.5"><Badge dot tone={decisionTone(c.expected_decision)}>{c.expected_decision}</Badge></td>
                      <td className="px-3.5 py-2.5">
                        {c.found ? <Badge dot tone={decisionTone(c.actual_decision)}>{c.actual_decision || '—'}</Badge> : <Badge dot tone="red">missing</Badge>}
                      </td>
                      <td className="px-3.5 py-2.5">
                        <Badge tone={c.decision_match ? 'green' : 'red'}>{c.decision_match ? 'yes' : 'no'}</Badge>
                      </td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right">{fmtMoney(c.expected_payable)}</td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right">{fmtMoney(c.actual_payable)}</td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right font-semibold" style={{ color: Number(c.abs_error) > 0 ? 'var(--danger-text)' : 'var(--success-text)' }}>
                        {fmtMoney(c.abs_error)}
                      </td>
                      <td className="px-3.5 py-2.5 text-center">
                        <Badge tone={c.exact_match ? 'green' : 'amber'}>{c.exact_match ? 'exact' : 'diff'}</Badge>
                      </td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right" style={{ color: 'var(--text-muted)' }}>
                        {c.fields_matched}/{c.fields_total}
                      </td>
                    </tr>
                  ))
                )}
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

  // Client-side Line Items filters & sort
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

  useEffect(() => {
    load();
  }, [load]);

  useEffect(() => {
    let active = true;
    let urlToRevoke = null;
    if (!selectedDocId) {
      setDocBlob(null);
      return;
    }
    fetchDocumentBlob(claimId, selectedDocId)
      .then((res) => {
        urlToRevoke = res.url;
        if (active) setDocBlob(res);
      })
      .catch(() => {
        if (active) setDocBlob(null);
      });
    return () => {
      active = false;
      if (urlToRevoke) URL.revokeObjectURL(urlToRevoke);
    };
  }, [claimId, selectedDocId]);

  const lineItems = useMemo(() => (Array.isArray(data?.line_items) ? data.line_items : []), [data]);

  const lineItemCategories = useMemo(() => {
    const set = new Set();
    for (const li of lineItems) {
      if (li.charge_category) set.add(li.charge_category);
    }
    return Array.from(set).sort();
  }, [lineItems]);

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
    const currentDecision = data?.claim?.decision || null;
    const currentPayable = data?.claim?.payable_amount ?? null;
    const isChanged =
      String(decision || '').toLowerCase() !== String(currentDecision || '').toLowerCase() ||
      Number(nextPayable) !== Number(currentPayable);
    if (isChanged && !overrideReason.trim()) {
      setError('Please enter a brief reason explaining why you are overriding the decision or payable amount.');
      return;
    }
    setSaving(true);
    try {
      await submitDecision(claimId, {
        decision,
        payable_amount: nextPayable,
        override_reason: overrideReason.trim() || null,
      });
      setOverrideReason('');
      setSaveMsg('Decision saved and queued for SOAP sync.');
      await load();
    } catch (err) {
      setError(err.message);
    } finally {
      setSaving(false);
    }
  }

  async function handleSoapRetry() {
    setError('');
    setSaveMsg('');
    try {
      await retrySoapSync(claimId);
      setSaveMsg('SOAP sync reset to pending.');
      await load();
    } catch (err) {
      setError(err.message);
    }
  }

  async function handleSoapReconcile() {
    setError('');
    setSaveMsg('');
    try {
      const res = await reconcileSoapSync(claimId);
      setSaveMsg(`SOAP reconciled: ${res.core_status_raw || res.coreStatusRaw || 'ok'}`);
      await load();
    } catch (err) {
      setError(err.message);
    }
  }

  async function handleSetNetwork(isNetwork) {
    setError('');
    setSaveMsg('');
    setUpdatingNetwork(true);
    try {
      await updateClaimNetwork(claimId, isNetwork);
      setSaveMsg(`Hospital network status set to ${isNetwork ? 'Network' : 'Non-Network'} and claim re-adjudicated.`);
      await load();
    } catch (err) {
      setError(err.message);
    } finally {
      setUpdatingNetwork(false);
    }
  }

  async function handleReadjudicate(options = {}) {
    setError('');
    setSaveMsg('');
    setReadjudicating(true);
    try {
      const res = await readjudicateClaim(claimId, options);
      if (res.requeued) {
        setSaveMsg(res.reason || 'Re-queued for reprocessing from the beginning.');
      } else if (res.updated) {
        setSaveMsg(`Re-adjudicated to v${res.decision_version}: ${res.decision} (${fmtMoney(res.payable_amount)}).`);
      } else {
        setSaveMsg(res.reason || 'No changes detected.');
      }
      await load();
    } catch (err) {
      setError(err.message);
    } finally {
      setReadjudicating(false);
    }
  }

  if (!data) {
    return (
      <div className="space-y-4">
        <button onClick={onBack} className="btn-secondary px-3 py-1.5 text-sm">← Back to queue</button>
        {error ? (
          <div className="rounded-xl border px-4 py-3 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
            {error}
          </div>
        ) : (
          <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
            <div className="card-surface p-4"><div className="skeleton-shimmer h-[480px] w-full" /></div>
            <div className="space-y-3">
              <div className="card-surface p-4"><div className="skeleton-shimmer h-20 w-full" /></div>
              <div className="card-surface p-4"><div className="skeleton-shimmer h-40 w-full" /></div>
              <div className="card-surface p-4"><div className="skeleton-shimmer h-44 w-full" /></div>
            </div>
          </div>
        )}
      </div>
    );
  }

  const { claim, documents, pages = [], field_citations = {}, fraud_flags, audit_events, adjudications = [], soap_sync_record } = data;
  const fraudEvidence = Array.isArray(claim.fraud_evidence) ? claim.fraud_evidence : [];
  const activePage = pages.find((p) => p.document_id === selectedDocId && p.page_number === targetPage) || null;
  const hasDistinctOcrText =
    activePage &&
    activePage.raw_script_text &&
    activePage.english_text &&
    activePage.raw_script_text.trim() !== activePage.english_text.trim();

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
    if (li.document_id) {
      return documents.find((d) => d.id === li.document_id) || null;
    }
    return null;
  }

  function handleJumpToFieldCitation(cite) {
    if (!cite) return;
    if (cite.document_id) {
      setSelectedDocId(cite.document_id);
      setTargetPage(cite.page_number || 1);
      return;
    }
    const match = findDocumentForCitation({ document_filename: cite.document_filename, source_page: cite.page_number });
    if (match) {
      setSelectedDocId(match.id);
      setTargetPage(cite.page_number || 1);
    }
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
    const historyPayload = chatMessages.slice(-6).map((m) => ({
      role: m.role === 'assistant' ? 'assistant' : 'user',
      content: m.text,
    }));
    const nextUserMsg = { id: `u-${Date.now()}`, role: 'user', text };
    setChatMessages((prev) => [...prev, nextUserMsg]);
    setChatInput('');
    setChatBusy(true);
    try {
      const reply = await askClaimCopilot(claimId, text, historyPayload);
      setChatMessages((prev) => [
        ...prev,
        {
          id: `a-${Date.now()}`,
          role: 'assistant',
          text: reply.answer,
          document_citations: Array.isArray(reply.document_citations) ? reply.document_citations : [],
          policy_citations: Array.isArray(reply.policy_citations) ? reply.policy_citations : [],
          tokens_in: reply.tokens_in ?? 0,
          tokens_out: reply.tokens_out ?? 0,
          estimated_cost_inr: reply.estimated_cost_inr ?? 0,
          model: reply.model,
        },
      ]);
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
      {/* Header Bar */}
      <div className="card-surface flex flex-wrap items-center justify-between gap-3 p-4">
        <div className="flex items-center gap-3">
          <button onClick={onBack} className="btn-secondary px-3 py-1.5 text-xs">
            ← Queue
          </button>
          <div>
            <div className="flex items-center gap-1.5">
              <h2 className="font-mono-num text-base font-bold" style={{ color: 'var(--text-primary)' }}>
                {claim.external_claim_id}
              </h2>
              <CopyButton value={claim.external_claim_id} label="Copy Claim ID" />
            </div>
            <div className="mt-0.5 flex flex-wrap items-center gap-x-2 gap-y-0.5 text-xs" style={{ color: 'var(--text-muted)' }}>
              <span className="inline-flex items-center gap-1">
                Policy: <span className="font-mono-num font-medium" style={{ color: 'var(--text-secondary)' }}>{claim.policy_number}</span>
                <CopyButton value={claim.policy_number} label="Copy Policy #" />
              </span>
              <span>·</span>
              <span className="inline-flex items-center">
                Rule: <strong className="ml-1 font-mono-num" style={{ color: 'var(--accent-text)' }}>{claim.rule_version}</strong>
                <InfoTooltip {...TOOLTIP_CONTENT.ruleVersion} />
              </span>
              <span>·</span>
              <span className="font-mono-num">v{claim.decision_version}</span>
            </div>
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            onClick={() => handleReadjudicate()}
            disabled={readjudicating || claim.status === 'processing'}
            className="btn-accent-outline px-3 py-1.5 text-xs"
          >
            {readjudicating
              ? (claim.status === 'failed' ? 'Retrying…' : 'Re-adjudicating…')
              : claim.status === 'processing'
                ? 'Processing…'
                : claim.status === 'failed'
                  ? 'Retry'
                  : 'Re-adjudicate'}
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
          {fraud_flags?.length > 0 && fraud_flags.map((f) => <Badge key={f} dot tone="red">{f}</Badge>)}
        </div>
      </div>

      {error && (
        <div className="rounded-xl border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
          {error}
        </div>
      )}
      {saveMsg && (
        <div className="rounded-xl border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--success-soft)', borderColor: 'var(--success-border)', color: 'var(--success-text)' }}>
          {saveMsg}
        </div>
      )}

      <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
        {/* Document Viewer */}
        <div className="card-surface p-4 flex flex-col">
          <div className="mb-3 flex flex-wrap items-center gap-2">
            <h3 className="mr-auto text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Documents</h3>
            {documents.map((doc) => {
              const active = selectedDocId === doc.id;
              return (
                <button
                  key={doc.id}
                  onClick={() => {
                    setSelectedDocId(doc.id);
                    setTargetPage(1);
                  }}
                  className="rounded-lg px-2.5 py-1 text-xs font-medium cursor-pointer"
                  style={{
                    backgroundColor: active ? 'var(--accent)' : 'var(--bg-elevated)',
                    color: active ? '#FFFFFF' : 'var(--text-secondary)',
                    border: `1px solid ${active ? 'var(--accent)' : 'var(--border-subtle)'}`,
                  }}
                >
                  {doc.original_filename}
                </button>
              );
            })}
          </div>
          <div
            className="h-[540px] overflow-hidden rounded-xl border"
            style={{ backgroundColor: 'var(--bg-input)', borderColor: 'var(--border-subtle)' }}
          >
            {docBlob ? (
              docBlob.type.startsWith('image/') ? (
                <img src={docBlob.url} alt="Claim document" className="h-full w-full object-contain" />
              ) : (
                <iframe
                  key={`${selectedDocId}-${targetPage}-${docBlob.url}`}
                  src={`${docBlob.url}#page=${targetPage}`}
                  title="Claim document PDF"
                  className="h-full w-full"
                />
              )
            ) : (
              <div className="flex h-full items-center justify-center text-sm" style={{ color: 'var(--text-muted)' }}>
                No document preview available
              </div>
            )}
          </div>
          {hasDistinctOcrText && (
            <div className="card-elevated mt-3 p-3 text-xs">
              <button
                type="button"
                onClick={() => setShowPageOcr((v) => !v)}
                className="flex w-full items-center justify-between font-medium cursor-pointer"
                style={{ color: 'var(--text-primary)' }}
              >
                <span>Extracted Page Text (Original / English) · p.{activePage.page_number} ({activePage.detected_language})</span>
                <span style={{ color: 'var(--accent-text)' }}>{showPageOcr ? 'Hide' : 'Show'}</span>
              </button>
              {showPageOcr && (
                <div className="mt-2.5 grid grid-cols-1 gap-2 md:grid-cols-2">
                  <div>
                    <div className="mb-1 text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>Original Script</div>
                    <pre
                      className="max-h-36 overflow-auto whitespace-pre-wrap rounded-lg p-2"
                      style={{ backgroundColor: 'var(--bg-input)', color: 'var(--text-secondary)' }}
                    >
                      {activePage.raw_script_text}
                    </pre>
                  </div>
                  <div>
                    <div className="mb-1 text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>English Text</div>
                    <pre
                      className="max-h-36 overflow-auto whitespace-pre-wrap rounded-lg p-2"
                      style={{ backgroundColor: 'var(--bg-input)', color: 'var(--text-secondary)' }}
                    >
                      {activePage.english_text}
                    </pre>
                  </div>
                </div>
              )}
            </div>
          )}
        </div>

        {/* Decision + Breakdown + SOAP + Copilot */}
        <div className="space-y-4">
          {/* Amount Cards */}
          <div className="grid grid-cols-3 gap-3">
            <div className="card-surface p-3.5">
              <div className="text-[11px] font-medium uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>Billed</div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--text-primary)' }}>
                {fmtMoney(claim.billed_amount)}
              </div>
            </div>
            <div className="card-surface p-3.5">
              <div className="text-[11px] font-medium uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>Deducted</div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--danger-text)' }}>
                {fmtMoney(claim.deducted_amount)}
              </div>
            </div>
            <div className="card-surface p-3.5">
              <div className="text-[11px] font-medium uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>Payable</div>
              <div className="font-mono-num mt-1 text-base font-bold" style={{ color: 'var(--success-text)' }}>
                {fmtMoney(claim.payable_amount)}
              </div>
            </div>
          </div>

          {/* Visual Payable Breakdown Bar */}
          <PayableBreakdownBar
            billed={claim.billed_amount}
            payable={claim.payable_amount}
            deducted={claim.deducted_amount}
          />

          {/* Decision Reason */}
          {claim.decision_reason && (
            <div
              className="rounded-xl border p-3.5"
              style={{ backgroundColor: 'var(--info-soft)', borderColor: 'var(--info-border)' }}
            >
              <div className="text-xs font-semibold" style={{ color: 'var(--info-text)' }}>Decision Reason</div>
              <p className="mt-1 text-xs leading-relaxed" style={{ color: 'var(--text-primary)' }}>{claim.decision_reason}</p>
            </div>
          )}

          {/* Extracted Fields */}
          {claim.extracted_fields && (
            <div className="card-surface p-3.5">
              <div className="mb-2 text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
                Extracted Fields <span className="font-normal" style={{ color: 'var(--text-muted)' }}>(click citation to jump)</span>
              </div>
              <div className="grid grid-cols-1 gap-2 text-xs sm:grid-cols-2">
                {[
                  ['patient_name', 'Patient Name', claim.extracted_fields.patient_name],
                  ['patient_age', 'Patient Age', claim.extracted_fields.patient_age],
                  ['hospital_name', 'Hospital', claim.extracted_fields.hospital_name],
                  ['admission_date', 'Admission Date', claim.extracted_fields.admission_date],
                  ['discharge_date', 'Discharge Date', claim.extracted_fields.discharge_date],
                  ['length_of_stay_days', 'Length of Stay', claim.extracted_fields.length_of_stay_days != null ? `${claim.extracted_fields.length_of_stay_days} day(s)` : null],
                  ['primary_diagnosis', 'Diagnosis', claim.extracted_fields.primary_diagnosis],
                  ['room_category', 'Room Category', claim.extracted_fields.room_category],
                  ['printed_bill_total', 'Total Billed', (claim.extracted_fields.printed_bill_total ?? claim.extracted_fields.total_billed) != null ? fmtMoney(claim.extracted_fields.printed_bill_total ?? claim.extracted_fields.total_billed) : null],
                ].map(([key, label, value]) => {
                  const cite = field_citations?.[key] || (key === 'printed_bill_total' ? field_citations?.total_billed : null);
                  if (value === null || value === undefined || value === '') return null;
                  return (
                    <div key={key} className="card-elevated flex flex-col px-2.5 py-2">
                      <span className="text-[10px] font-medium uppercase tracking-wide" style={{ color: 'var(--text-muted)' }}>{label}</span>
                      <div className="mt-0.5 flex flex-wrap items-center justify-between gap-1">
                        <span className={key === 'printed_bill_total' ? 'font-mono-num font-semibold' : 'font-medium'} style={{ color: 'var(--text-primary)' }}>
                          {String(value)}
                        </span>
                        {cite && (
                          <button
                            type="button"
                            onClick={() => handleJumpToFieldCitation(cite)}
                            className="text-[10px] font-medium hover:underline cursor-pointer"
                            style={{ color: 'var(--accent-text)' }}
                          >
                            [{cite.document_filename || cite.page_type || 'doc'} · p.{cite.page_number || 1}]
                          </button>
                        )}
                      </div>
                    </div>
                  );
                })}
              </div>
            </div>
          )}

          {/* Hospital Network Status */}
          <div
            className="rounded-xl border p-3.5"
            style={{
              backgroundColor: isNetUnknown ? 'var(--warning-soft)' : 'var(--bg-surface)',
              borderColor: isNetUnknown ? 'var(--warning-border)' : 'var(--border-subtle)',
            }}
          >
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div>
                <div className="flex items-center text-xs font-semibold" style={{ color: 'var(--text-primary)' }}>
                  Hospital Network Status
                  <InfoTooltip {...TOOLTIP_CONTENT.nonNetwork} />
                </div>
                <div className="mt-1.5 flex items-center gap-2 text-xs">
                  <Badge dot tone={isNetUnknown ? 'amber' : isNet ? 'green' : 'red'}>
                    {isNetUnknown ? 'Unknown' : isNet ? 'Network' : 'Non-Network'}
                  </Badge>
                  {claim.extracted_fields?.hospital_name && (
                    <span style={{ color: 'var(--text-muted)' }}>{claim.extracted_fields.hospital_name}</span>
                  )}
                </div>
              </div>
              <div className="flex items-center gap-2">
                <button
                  type="button"
                  disabled={updatingNetwork || claim.status === 'processing'}
                  onClick={() => handleSetNetwork(true)}
                  className="rounded-lg px-3 py-1.5 text-xs font-semibold cursor-pointer disabled:opacity-50"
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
                  className="rounded-lg px-3 py-1.5 text-xs font-semibold cursor-pointer disabled:opacity-50"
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
            {isNetUnknown && (
              <p className="mt-2 text-xs" style={{ color: 'var(--warning-text)' }}>
                Network status is unknown. Select Network or Non-Network to re-adjudicate this claim.
              </p>
            )}
          </div>

          {/* Officer Decision Form */}
          <form onSubmit={handleSaveDecision} className="card-surface space-y-3 p-4">
            <h3 className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Officer Decision</h3>
            <div className="grid grid-cols-2 gap-3">
              <div>
                <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Decision</label>
                <select
                  value={decision}
                  onChange={(e) => setDecision(e.target.value)}
                  className="input-themed mt-1 w-full px-3 py-2 text-sm"
                >
                  <option value="approve">approve</option>
                  <option value="partial">partial</option>
                  <option value="reject">reject</option>
                  <option value="query">query</option>
                </select>
              </div>
              <div>
                <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>Payable Amount (₹)</label>
                <input
                  type="number"
                  step="0.01"
                  min="0"
                  value={payable}
                  onChange={(e) => setPayable(e.target.value)}
                  className="input-themed font-mono-num mt-1 w-full px-3 py-2 text-sm"
                />
              </div>
            </div>
            <div>
              <label className="block text-xs font-medium" style={{ color: 'var(--text-muted)' }}>
                Override Reason (required when changing decision or payable)
              </label>
              <input
                type="text"
                value={overrideReason}
                onChange={(e) => setOverrideReason(e.target.value)}
                placeholder="Reason for adjustment..."
                className="input-themed mt-1 w-full px-3 py-2 text-sm"
              />
            </div>
            <div className="flex flex-wrap items-center justify-between gap-2 pt-1">
              <button type="submit" disabled={saving} className="btn-primary px-4 py-2 text-sm">
                {saving ? 'Saving…' : 'Save Decision'}
              </button>
              <div className="flex items-center gap-2 text-xs">
                {soap_sync_record && (
                  <>
                    <span style={{ color: 'var(--text-muted)' }}>SOAP:</span>
                    <Badge dot tone={soap_sync_record.soap_status === 'synced' ? 'green' : soap_sync_record.soap_status === 'failed' ? 'red' : 'amber'}>
                      {soap_sync_record.soap_status}
                    </Badge>
                    {soap_sync_record.soap_status === 'failed' && (
                      <button
                        type="button"
                        onClick={handleSoapRetry}
                        className="rounded-lg px-2.5 py-1 font-semibold text-white cursor-pointer"
                        style={{ backgroundColor: 'var(--warning)' }}
                      >
                        Retry SOAP
                      </button>
                    )}
                  </>
                )}
                <button type="button" onClick={handleSoapReconcile} className="btn-secondary px-2.5 py-1 text-xs">
                  Reconcile
                </button>
              </div>
            </div>
          </form>

          {/* Category Spend Bars */}
          <CategorySpendBars lineItems={lineItems} />

          {/* Fraud Evidence */}
          {fraudEvidence.length > 0 && (
            <div
              className="rounded-xl border p-4"
              style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)' }}
            >
              <h3 className="mb-2 text-sm font-semibold" style={{ color: 'var(--danger-text)' }}>Fraud Evidence</h3>
              <pre className="max-h-40 overflow-auto text-xs" style={{ color: 'var(--text-primary)' }}>
                {JSON.stringify(fraudEvidence, null, 2)}
              </pre>
            </div>
          )}

          {/* Audit Trail */}
          <div className="card-surface p-4">
            <h3 className="mb-2 text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>Audit Trail</h3>
            <div className="max-h-48 space-y-2 overflow-y-auto text-xs">
              {audit_events.length === 0 ? (
                <p style={{ color: 'var(--text-muted)' }}>No audit events yet.</p>
              ) : (
                audit_events.map((ev) => (
                  <div key={ev.id} className="card-elevated p-2.5">
                    <div className="flex justify-between font-medium" style={{ color: 'var(--text-primary)' }}>
                      <span>{ev.event_type}</span>
                      <span className="font-mono-num text-[10px]" style={{ color: 'var(--text-muted)' }}>
                        {new Date(ev.created_at).toLocaleString()}
                      </span>
                    </div>
                    <div className="mt-0.5 text-[11px]" style={{ color: 'var(--text-muted)' }}>
                      by {ev.actor_label} ({ev.actor_type})
                    </div>
                  </div>
                ))
              )}
            </div>
          </div>

          {/* Grounded Claim Copilot */}
          <div className="card-surface overflow-hidden" style={{ borderColor: 'var(--accent-border)' }}>
            <button
              type="button"
              onClick={() => setCopilotOpen((v) => !v)}
              className="flex w-full items-center justify-between px-4 py-3 text-left cursor-pointer"
            >
              <div>
                <div className="text-sm font-semibold" style={{ color: 'var(--text-primary)' }}>
                  Ask Drishti — Grounded Claim Copilot
                </div>
                <div className="text-[11px]" style={{ color: 'var(--text-muted)' }}>
                  Grounded on this claim&apos;s documents &amp; {claim.rule_version} policy clauses · Read-only
                </div>
              </div>
              <Badge tone="violet">{copilotOpen ? 'Collapse' : 'Open'}</Badge>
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
                      className="rounded-full border px-2.5 py-1 text-[11px] font-medium cursor-pointer disabled:opacity-50"
                      style={{
                        backgroundColor: 'var(--accent-soft)',
                        borderColor: 'var(--accent-border)',
                        color: 'var(--accent-text)',
                      }}
                    >
                      {prompt}
                    </button>
                  ))}
                </div>

                {chatMessages.length > 0 && (
                  <div className="max-h-80 space-y-2.5 overflow-y-auto pr-1">
                    {chatMessages.map((msg) => (
                      <div
                        key={msg.id}
                        className="rounded-xl p-3 text-xs"
                        style={{
                          marginLeft: msg.role === 'user' ? '2rem' : '0',
                          marginRight: msg.role === 'assistant' ? '0.5rem' : '0',
                          backgroundColor: msg.role === 'user' ? 'var(--bg-elevated)' : 'var(--bg-input)',
                          border: `1px solid ${msg.role === 'user' ? 'var(--border-subtle)' : 'var(--accent-border)'}`,
                          color: 'var(--text-primary)',
                        }}
                      >
                        <div className="whitespace-pre-wrap leading-relaxed">{msg.text}</div>

                        {msg.role === 'assistant' && msg.document_citations?.length > 0 && (
                          <div className="mt-2 flex flex-wrap gap-1.5">
                            {msg.document_citations.map((cite, idx) => (
                              <button
                                key={`${msg.id}-doc-${idx}`}
                                type="button"
                                title={cite.excerpt || 'Jump to cited page'}
                                onClick={() =>
                                  handleJumpToCitation({
                                    document_filename: cite.filename,
                                    source_page: cite.page,
                                  })
                                }
                                className="inline-flex items-center rounded-md border px-2 py-0.5 text-[11px] font-medium cursor-pointer"
                                style={{
                                  backgroundColor: 'var(--info-soft)',
                                  borderColor: 'var(--info-border)',
                                  color: 'var(--info-text)',
                                }}
                              >
                                {cite.filename} · p.{cite.page}
                              </button>
                            ))}
                          </div>
                        )}

                        {msg.role === 'assistant' && msg.policy_citations?.length > 0 && (
                          <div className="mt-2 space-y-1">
                            {msg.policy_citations.map((pc, idx) => (
                              <div
                                key={`${msg.id}-pol-${idx}`}
                                className="rounded-lg border px-2.5 py-1.5 text-[11px]"
                                style={{
                                  backgroundColor: 'var(--accent-soft)',
                                  borderColor: 'var(--accent-border)',
                                  color: 'var(--text-primary)',
                                }}
                              >
                                <span className="font-semibold" style={{ color: 'var(--accent-text)' }}>{pc.clause}</span>
                                {pc.title && <span> · {pc.title}</span>}
                                {pc.relevance && <div className="mt-0.5" style={{ color: 'var(--text-secondary)' }}>{pc.relevance}</div>}
                              </div>
                            ))}
                          </div>
                        )}

                        {msg.role === 'assistant' && (
                          <div className="font-mono-num mt-1.5 text-[10px]" style={{ color: 'var(--text-faint)' }}>
                            {msg.tokens_in} / {msg.tokens_out} tokens · {fmtInrCost(msg.estimated_cost_inr)}
                          </div>
                        )}
                      </div>
                    ))}
                  </div>
                )}

                {chatError && (
                  <div className="rounded-lg border px-2.5 py-1.5 text-xs" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
                    {chatError}
                  </div>
                )}

                <form
                  onSubmit={(e) => {
                    e.preventDefault();
                    handleSendChat(chatInput);
                  }}
                  className="flex gap-2"
                >
                  <input
                    type="text"
                    value={chatInput}
                    maxLength={1000}
                    onChange={(e) => setChatInput(e.target.value)}
                    placeholder="Ask about this claim's documents or policy clauses..."
                    className="input-themed flex-1 px-3 py-2 text-xs"
                  />
                  <button type="submit" disabled={chatBusy || !chatInput.trim()} className="btn-primary px-3.5 py-2 text-xs">
                    {chatBusy ? 'Asking…' : 'Ask'}
                  </button>
                </form>
              </div>
            )}
          </div>
        </div>
      </div>

      {/* Bottom Tabbed Panel: Line Items / Extracted Pages / Adjudication Versions */}
      <div className="card-surface p-4">
        <div className="mb-3 flex flex-wrap items-center justify-between gap-2 border-b pb-3" style={{ borderColor: 'var(--border-subtle)' }}>
          <div className="flex flex-wrap gap-1.5">
            {[
              ['line_items', `Line Items (${lineItems.length})`],
              ['pages', `Extracted Pages (${pages.length})`],
              ['snapshots', `Adjudication Versions (${adjudications.length})`],
            ].map(([key, label]) => (
              <button
                key={key}
                onClick={() => setActiveTab(key)}
                className="rounded-lg px-3 py-1.5 text-xs font-semibold cursor-pointer"
                style={{
                  backgroundColor: activeTab === key ? 'var(--accent)' : 'var(--bg-elevated)',
                  color: activeTab === key ? '#FFFFFF' : 'var(--text-secondary)',
                }}
              >
                {label}
              </button>
            ))}
          </div>

          {activeTab === 'line_items' && (
            <div className="flex flex-wrap items-center gap-2 text-xs">
              <select
                value={categoryFilter}
                onChange={(e) => setCategoryFilter(e.target.value)}
                className="input-themed px-2.5 py-1 text-xs"
              >
                <option value="">All categories</option>
                {lineItemCategories.map((cat) => (
                  <option key={cat} value={cat}>{cat}</option>
                ))}
              </select>
              <label
                className="inline-flex items-center gap-1.5 rounded-lg border px-2.5 py-1 cursor-pointer select-none"
                style={{
                  backgroundColor: deductedOnly ? 'var(--danger-soft)' : 'var(--bg-elevated)',
                  borderColor: deductedOnly ? 'var(--danger-border)' : 'var(--border-subtle)',
                  color: deductedOnly ? 'var(--danger-text)' : 'var(--text-secondary)',
                }}
              >
                <input
                  type="checkbox"
                  checked={deductedOnly}
                  onChange={(e) => setDeductedOnly(e.target.checked)}
                  className="accent-rose-500"
                />
                Deducted only
              </label>
              <span className="font-mono-num text-[11px]" style={{ color: 'var(--text-muted)' }}>
                {visibleLineItems.length}/{lineItems.length}
              </span>
            </div>
          )}
        </div>

        {activeTab === 'line_items' && (
          <div className="overflow-x-auto">
            <div className="mb-2 flex flex-wrap items-center gap-3 text-[11px]" style={{ color: 'var(--text-muted)' }}>
              <span className="inline-flex items-center">Policy Reference:</span>
              <span className="inline-flex items-center font-medium" style={{ color: 'var(--text-secondary)' }}>
                Clause 4.2 <InfoTooltip {...TOOLTIP_CONTENT.clause42} />
              </span>
              <span className="inline-flex items-center font-medium" style={{ color: 'var(--text-secondary)' }}>
                Clause 5.1 <InfoTooltip {...TOOLTIP_CONTENT.clause51} />
              </span>
            </div>
            <table className="min-w-full text-sm">
              <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                <tr>
                  <SortableTh label="Description" sortKey="description" sortState={liSort} onSort={toggleLiSort} />
                  <SortableTh label="Category" sortKey="charge_category" sortState={liSort} onSort={toggleLiSort} />
                  <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Source</th>
                  <SortableTh label="Billed ₹" sortKey="billed_amount" sortState={liSort} onSort={toggleLiSort} align="right" />
                  <SortableTh label="Deducted ₹" sortKey="deducted_amount" sortState={liSort} onSort={toggleLiSort} align="right" />
                  <SortableTh label="Payable ₹" sortKey="payable_amount" sortState={liSort} onSort={toggleLiSort} align="right" />
                  <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Rule / Citation</th>
                </tr>
              </thead>
              <tbody>
                {visibleLineItems.length === 0 ? (
                  <tr>
                    <td colSpan={7} className="px-4 py-6 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
                      No line items match the current filter.
                    </td>
                  </tr>
                ) : (
                  visibleLineItems.map((li) => (
                    <Fragment key={li.id}>
                      <tr style={{ borderBottom: '1px solid var(--border-subtle)' }}>
                        <td className="px-3.5 py-2.5" style={{ color: 'var(--text-primary)' }}>{li.description}</td>
                        <td className="px-3.5 py-2.5 text-xs"><Badge tone="slate">{li.charge_category}</Badge></td>
                        <td className="px-3.5 py-2.5 text-xs" style={{ color: 'var(--text-muted)' }}>
                          {findDocumentForCitation(li) ? (
                            <button
                              type="button"
                              onClick={() => handleJumpToCitation(li)}
                              className="text-left hover:underline cursor-pointer"
                              style={{ color: 'var(--accent-text)' }}
                            >
                              {li.document_filename || 'View'} p.{li.source_page || 1}
                            </button>
                          ) : (
                            <span>{li.document_filename || '—'} p.{li.source_page}</span>
                          )}
                        </td>
                        <td className="font-mono-num px-3.5 py-2.5 text-right">{fmtMoney(li.billed_amount)}</td>
                        <td className="font-mono-num px-3.5 py-2.5 text-right font-medium" style={{ color: Number(li.deducted_amount) > 0 ? 'var(--danger-text)' : 'var(--text-muted)' }}>
                          {fmtMoney(li.deducted_amount)}
                        </td>
                        <td className="font-mono-num px-3.5 py-2.5 text-right font-medium" style={{ color: 'var(--success-text)' }}>
                          {fmtMoney(li.payable_amount)}
                        </td>
                        <td className="px-3.5 py-2.5 text-xs">
                          <div className="flex flex-col items-start gap-1">
                            {(li.policy_citation?.clause || li.rule_trace_json?.policy_clause) && (
                              <span
                                className="inline-flex items-center rounded-md px-1.5 py-0.5 text-[11px] font-medium"
                                style={{ backgroundColor: 'var(--accent-soft)', color: 'var(--accent-text)' }}
                              >
                                {li.policy_citation?.clause || li.rule_trace_json?.policy_clause}
                                {(li.policy_citation?.summary || li.rule_trace_json?.policy_rule_summary)
                                  ? ` — ${li.policy_citation?.summary || li.rule_trace_json?.policy_rule_summary}`
                                  : ''}
                              </span>
                            )}
                            <button
                              onClick={() => setExpandedRule(expandedRule === li.id ? null : li.id)}
                              className="hover:underline cursor-pointer"
                              style={{ color: 'var(--info-text)' }}
                            >
                              {li.deduction_rule_code || 'trace'}
                            </button>
                          </div>
                        </td>
                      </tr>
                      {expandedRule === li.id && (
                        <tr style={{ backgroundColor: 'var(--bg-elevated)' }}>
                          <td colSpan={7} className="space-y-2 px-4 py-3">
                            <div>
                              <div className="text-[10px] font-semibold uppercase" style={{ color: 'var(--text-muted)' }}>Rule Trace</div>
                              <pre className="overflow-x-auto text-xs" style={{ color: 'var(--text-secondary)' }}>
                                {JSON.stringify(li.rule_trace_json, null, 2)}
                              </pre>
                            </div>
                            {li.policy_citation && (
                              <div>
                                <div className="text-[10px] font-semibold uppercase" style={{ color: 'var(--text-muted)' }}>Verified Policy Citation</div>
                                <pre className="overflow-x-auto text-xs" style={{ color: 'var(--success-text)' }}>
                                  {JSON.stringify(li.policy_citation, null, 2)}
                                </pre>
                              </div>
                            )}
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
            {pages.length === 0 ? (
              <p className="text-sm" style={{ color: 'var(--text-muted)' }}>No extracted pages yet.</p>
            ) : (
              pages.map((p) => (
                <div key={p.id} className="card-elevated p-3 text-xs">
                  <div className="mb-2 flex flex-wrap items-center gap-2">
                    <span className="font-semibold" style={{ color: 'var(--text-primary)' }}>Page {p.page_number}</span>
                    <Badge tone="blue">{p.page_type}</Badge>
                    <Badge tone="slate">lang: {p.detected_language}</Badge>
                    {p.is_handwritten && <Badge tone="amber">handwritten</Badge>}
                    {p.confidence != null && <span className="font-mono-num" style={{ color: 'var(--text-muted)' }}>conf: {p.confidence}</span>}
                  </div>
                  <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                    <div>
                      <div className="mb-1 font-medium" style={{ color: 'var(--text-muted)' }}>Raw Script Text</div>
                      <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded-lg p-2.5" style={{ backgroundColor: 'var(--bg-input)', color: 'var(--text-secondary)' }}>
                        {p.raw_script_text || '—'}
                      </pre>
                    </div>
                    <div>
                      <div className="mb-1 font-medium" style={{ color: 'var(--text-muted)' }}>English Translation</div>
                      <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded-lg p-2.5" style={{ backgroundColor: 'var(--bg-input)', color: 'var(--text-secondary)' }}>
                        {p.english_text || '—'}
                      </pre>
                    </div>
                  </div>
                </div>
              ))
            )}
          </div>
        )}

        {activeTab === 'snapshots' && (
          <div className="overflow-x-auto">
            <table className="min-w-full text-sm">
              <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                <tr className="text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>
                  <th className="px-3.5 py-2.5">Version</th>
                  <th className="px-3.5 py-2.5">Rule</th>
                  <th className="px-3.5 py-2.5">Decision</th>
                  <th className="px-3.5 py-2.5 text-right">Billed</th>
                  <th className="px-3.5 py-2.5 text-right">Deducted</th>
                  <th className="px-3.5 py-2.5 text-right">Payable</th>
                  <th className="px-3.5 py-2.5">Fraud Flags</th>
                  <th className="px-3.5 py-2.5">Created</th>
                </tr>
              </thead>
              <tbody>
                {adjudications.length === 0 ? (
                  <tr>
                    <td colSpan={8} className="px-3.5 py-6 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
                      No adjudication snapshots yet.
                    </td>
                  </tr>
                ) : (
                  adjudications.map((a) => (
                    <tr key={a.id} style={{ borderBottom: '1px solid var(--border-subtle)' }}>
                      <td className="font-mono-num px-3.5 py-2.5 font-semibold">v{a.decision_version}</td>
                      <td className="px-3.5 py-2.5"><Badge tone={String(a.rule_version || '').includes('v2') ? 'violet' : 'blue'}>{a.rule_version}</Badge></td>
                      <td className="px-3.5 py-2.5"><Badge dot tone={decisionTone(a.decision)}>{a.decision}</Badge></td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right">{fmtMoney(a.billed_amount)}</td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right" style={{ color: 'var(--danger-text)' }}>{fmtMoney(a.deducted_amount)}</td>
                      <td className="font-mono-num px-3.5 py-2.5 text-right" style={{ color: 'var(--success-text)' }}>{fmtMoney(a.payable_amount)}</td>
                      <td className="px-3.5 py-2.5">
                        <div className="flex flex-wrap gap-1">
                          {a.fraud_flags?.length ? a.fraud_flags.map((f) => <Badge key={f} dot tone="red">{f}</Badge>) : '—'}
                        </div>
                      </td>
                      <td className="px-3.5 py-2.5 text-xs" style={{ color: 'var(--text-muted)' }}>{new Date(a.created_at).toLocaleString()}</td>
                    </tr>
                  ))
                )}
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
  const [queueMode, setQueueMode] = useState('all'); // 'all' | 'needs_action' | 'daycare' | 'fraud'
  const [statusFilter, setStatusFilter] = useState('');
  const [decisionFilter, setDecisionFilter] = useState('');
  const [typeFilter, setTypeFilter] = useState('');
  const [ruleFilter, setRuleFilter] = useState('');
  const [networkFilter, setNetworkFilter] = useState('');
  const [search, setSearch] = useState('');
  const [showCharts, setShowCharts] = useState(true);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [selectedClaimId, setSelectedClaimId] = useState(null);
  const [showUpload, setShowUpload] = useState(false);

  const searchInputRef = useRef(null);
  const { sortState: qSort, toggleSort: toggleQSort } = useTableSort('updated_at', 'desc');

  // Apply & persist theme
  useEffect(() => {
    document.documentElement.setAttribute('data-theme', theme);
    try {
      localStorage.setItem(THEME_KEY, theme);
    } catch {
      // ignore storage errors
    }
  }, [theme]);

  // '/' keyboard shortcut to focus search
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
    const onUnauthorized = () => {
      setUser(null);
      setSelectedClaimId(null);
    };
    window.addEventListener('starr:unauthorized', onUnauthorized);
    return () => window.removeEventListener('starr:unauthorized', onUnauthorized);
  }, []);

  // Load full queue once (zero extra API calls when filtering/sorting client-side)
  const loadQueue = useCallback(async () => {
    if (!user) return;
    setLoading(true);
    setError('');
    try {
      const [items, turnaround] = await Promise.all([
        listClaims({}),
        getTurnaroundMetrics().catch(() => null),
      ]);
      setClaims(Array.isArray(items) ? items : []);
      if (turnaround) setMetrics(turnaround);
    } catch (err) {
      setError(err.message);
    } finally {
      setLoading(false);
    }
  }, [user]);

  useEffect(() => {
    if (topTab === 'claims') {
      loadQueue();
    }
  }, [topTab, loadQueue]);

  // Preset counts computed client-side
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

  // Distinct rule versions available in data
  const availableRuleVersions = useMemo(() => {
    const set = new Set();
    for (const c of claims) {
      if (c.rule_version) set.add(c.rule_version);
    }
    return Array.from(set).sort();
  }, [claims]);

  // Client-side filtered + sorted claims
  const visibleClaims = useMemo(() => {
    const q = search.trim().toLowerCase();
    const filtered = claims.filter((c) => {
      // Preset tab
      if (queueMode === 'needs_action') {
        const eff = c.effective_network_hospital ?? c.network_hospital;
        const needs =
          c.status === 'failed' ||
          c.decision === 'query' ||
          (Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0) ||
          (eff === null && c.status === 'ready');
        if (!needs) return false;
      } else if (queueMode === 'daycare') {
        if (String(c.claim_type || '').toLowerCase() !== 'daycare') return false;
      } else if (queueMode === 'fraud') {
        if (!(Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0)) return false;
      }

      // Column filters
      if (statusFilter && String(c.status || '').toLowerCase() !== statusFilter.toLowerCase()) return false;
      if (decisionFilter && String(c.decision || '').toLowerCase() !== decisionFilter.toLowerCase()) return false;
      if (typeFilter && String(c.claim_type || '').toLowerCase() !== typeFilter.toLowerCase()) return false;
      if (ruleFilter && String(c.rule_version || '') !== ruleFilter) return false;
      if (networkFilter && networkLabel(c) !== networkFilter) return false;

      // Global search
      if (q) {
        const haystack = [
          c.external_claim_id,
          c.policy_number,
          c.patient_name,
          c.hospital_name,
          c.extracted_fields?.hospital_name,
          c.primary_diagnosis,
          c.extracted_fields?.primary_diagnosis,
        ]
          .filter(Boolean)
          .join(' ')
          .toLowerCase();
        if (!haystack.includes(q)) return false;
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
        case 'updated_at': {
          const at = new Date(a.updated_at || a.created_at || 0).getTime();
          const bt = new Date(b.updated_at || b.created_at || 0).getTime();
          return (at - bt) * mult;
        }
        default:
          return 0;
      }
    });
  }, [claims, queueMode, statusFilter, decisionFilter, typeFilter, ruleFilter, networkFilter, search, qSort]);

  // Active filter chips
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

  function toggleTheme() {
    setTheme((prev) => (prev === 'dark' ? 'light' : 'dark'));
  }

  if (!user) {
    return <LoginScreen onLoggedIn={(u) => setUser(u)} theme={theme} onToggleTheme={toggleTheme} />;
  }

  const displayName = user.display_name || (user.email ? user.email.split('@')[0] : 'Officer');

  return (
    <div className="min-h-screen" style={{ backgroundColor: 'var(--bg-canvas)' }}>
      {/* Top Glass Header */}
      <header className="header-glass sticky top-0 z-40">
        <div className="mx-auto flex max-w-7xl flex-wrap items-center justify-between gap-3 px-4 py-3">
          <div className="flex items-center gap-5">
            <button
              onClick={() => {
                setTopTab('claims');
                setSelectedClaimId(null);
              }}
              className="flex items-center gap-2.5 text-left cursor-pointer"
            >
              <div
                className="flex h-8 w-8 items-center justify-center rounded-xl text-xs font-extrabold text-white shadow-sm"
                style={{ background: 'linear-gradient(135deg, #7C3AED, #4F46E5)' }}
              >
                SD
              </div>
              <div>
                <div className="flex items-center gap-1.5 text-sm font-bold leading-none" style={{ color: 'var(--text-primary)' }}>
                  StarrDrishti
                  <span
                    className="live-dot inline-block h-1.5 w-1.5 rounded-full"
                    style={{ backgroundColor: 'var(--success)' }}
                    title="Workbench live"
                  />
                </div>
                <div className="mt-0.5 text-[10px] font-medium" style={{ color: 'var(--text-muted)' }}>
                  Officer Workbench
                </div>
              </div>
            </button>

            <nav className="flex gap-1 rounded-xl p-1" style={{ backgroundColor: 'var(--bg-elevated)', border: '1px solid var(--border-subtle)' }}>
              {[
                ['claims', 'Claims Queue'],
                ['evals', 'Evals'],
              ].map(([key, label]) => {
                const active = topTab === key;
                return (
                  <button
                    key={key}
                    onClick={() => {
                      setTopTab(key);
                      if (key === 'claims') setSelectedClaimId(null);
                    }}
                    className="rounded-lg px-3 py-1 text-xs font-semibold cursor-pointer"
                    style={{
                      backgroundColor: active ? 'var(--accent)' : 'transparent',
                      color: active ? '#FFFFFF' : 'var(--text-secondary)',
                    }}
                  >
                    {label}
                  </button>
                );
              })}
            </nav>
          </div>

          <div className="flex items-center gap-2.5 text-xs">
            <div className="hidden items-center gap-2 md:flex">
              <span style={{ color: 'var(--text-secondary)' }}>
                {getGreeting()}, <strong style={{ color: 'var(--text-primary)' }}>{displayName}</strong>
              </span>
              <Badge tone="violet">{user.role}</Badge>
            </div>
            <ThemeToggle theme={theme} onToggle={toggleTheme} />
            <button
              onClick={() => {
                clearAuth();
                setUser(null);
                setSelectedClaimId(null);
              }}
              className="btn-secondary px-2.5 py-1.5 text-xs"
            >
              Sign out
            </button>
          </div>
        </div>
      </header>

      <main className="mx-auto max-w-7xl px-4 py-5">
        {topTab === 'evals' ? (
          <EvalsView />
        ) : selectedClaimId ? (
          <ClaimDetailView
            claimId={selectedClaimId}
            onBack={() => {
              setSelectedClaimId(null);
              loadQueue();
            }}
          />
        ) : (
          <div className="space-y-4">
            {/* Turnaround KPI Strip */}
            <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-6">
              {[
                { label: 'Avg AI TAT', value: metrics ? fmtMs(metrics.avg_ai_processing_ms) : '—', tooltip: TOOLTIP_CONTENT.avgAiTat, tone: 'var(--text-primary)' },
                { label: 'P95 AI TAT', value: metrics ? fmtMs(metrics.p95_ai_processing_ms) : '—', tooltip: TOOLTIP_CONTENT.p95AiTat, tone: 'var(--accent-text)' },
                { label: 'Avg Review TAT', value: metrics && metrics.reviewed_claims > 0 ? fmtMs(metrics.avg_officer_review_ms) : '—', tooltip: TOOLTIP_CONTENT.avgReviewTat, tone: 'var(--text-primary)' },
                { label: 'STP Rate', value: metrics ? `${metrics.stp_rate_pct}%` : '—', tooltip: TOOLTIP_CONTENT.stpRate, tone: 'var(--success-text)' },
                { label: 'Override Rate', value: metrics ? `${metrics.override_rate_pct}%` : '—', tooltip: TOOLTIP_CONTENT.overrideRate, tone: 'var(--warning-text)' },
                { label: 'Avg ₹/Claim', value: metrics ? fmtInrCost(metrics.avg_cost_inr_per_claim) : '—', tooltip: TOOLTIP_CONTENT.avgCost, tone: 'var(--text-primary)' },
              ].map((kpi) => (
                <div key={kpi.label} className="card-surface p-3.5">
                  <div className="flex items-center text-[11px] font-medium" style={{ color: 'var(--text-muted)' }}>
                    <span>{kpi.label}</span>
                    <InfoTooltip {...kpi.tooltip} />
                  </div>
                  {loading && !metrics ? (
                    <div className="skeleton-shimmer mt-2 h-5 w-16" />
                  ) : (
                    <div className="font-mono-num mt-1 text-base font-bold" style={{ color: kpi.tone }}>
                      {kpi.value}
                    </div>
                  )}
                </div>
              ))}
            </div>

            {/* Visual Analytics Graphs (Client-Side SVG/CSS) */}
            <div>
              <div className="mb-2 flex items-center justify-between">
                <span className="text-[11px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>
                  Queue Insights ({visibleClaims.length} claims in view)
                </span>
                <button
                  type="button"
                  onClick={() => setShowCharts((v) => !v)}
                  className="text-xs font-medium hover:underline cursor-pointer"
                  style={{ color: 'var(--accent-text)' }}
                >
                  {showCharts ? 'Hide charts' : 'Show charts'}
                </button>
              </div>
              {showCharts && (
                <div className="grid grid-cols-1 gap-3 md:grid-cols-3">
                  <DecisionDonutChart claims={visibleClaims} />
                  <FinancialExposureChart claims={visibleClaims} />
                  <PortfolioSignalsChart claims={visibleClaims} />
                </div>
              )}
            </div>

            {/* Presets + Global Search + Upload */}
            <div className="card-surface space-y-3 p-3.5">
              <div className="flex flex-wrap items-center gap-2">
                <div className="flex flex-wrap items-center gap-1 rounded-xl p-1" style={{ backgroundColor: 'var(--bg-elevated)', border: '1px solid var(--border-subtle)' }}>
                  {[
                    ['all', `All Claims`, presetCounts.all, 'var(--accent)'],
                    ['needs_action', `Needs Action`, presetCounts.needsAction, 'var(--warning)'],
                    ['daycare', `Day-care (v2)`, presetCounts.daycare, '#7C3AED'],
                    ['fraud', `Fraud Flagged`, presetCounts.fraud, 'var(--danger)'],
                  ].map(([key, label, count, activeColor]) => {
                    const active = queueMode === key;
                    return (
                      <button
                        key={key}
                        type="button"
                        onClick={() => setQueueMode(key)}
                        className="inline-flex items-center gap-1.5 rounded-lg px-2.5 py-1 text-xs font-semibold cursor-pointer"
                        style={{
                          backgroundColor: active ? activeColor : 'transparent',
                          color: active ? '#FFFFFF' : 'var(--text-secondary)',
                        }}
                      >
                        <span>{label}</span>
                        <span
                          className="font-mono-num rounded-full px-1.5 py-0.2 text-[10px]"
                          style={{
                            backgroundColor: active ? 'rgba(255,255,255,0.22)' : 'var(--bg-surface)',
                            color: active ? '#FFFFFF' : 'var(--text-muted)',
                          }}
                        >
                          {count}
                        </span>
                      </button>
                    );
                  })}
                </div>

                <div className="relative flex-1 min-w-[220px]">
                  <input
                    ref={searchInputRef}
                    type="text"
                    placeholder="Search ID, policy, patient, hospital, diagnosis… (press /)"
                    value={search}
                    onChange={(e) => setSearch(e.target.value)}
                    className="input-themed w-full px-3 py-1.5 pr-8 text-xs"
                  />
                  {search && (
                    <button
                      type="button"
                      onClick={() => setSearch('')}
                      aria-label="Clear search"
                      className="absolute right-2 top-1/2 -translate-y-1/2 text-xs hover:opacity-100 opacity-60 cursor-pointer"
                      style={{ color: 'var(--text-muted)' }}
                    >
                      ✕
                    </button>
                  )}
                </div>

                <button onClick={loadQueue} className="btn-secondary px-3 py-1.5 text-xs">
                  Refresh
                </button>
                <button onClick={() => setShowUpload(true)} className="btn-primary px-3.5 py-1.5 text-xs">
                  + Upload Claim
                </button>
              </div>

              {/* Per-column filters row */}
              <div className="flex flex-wrap items-center gap-2 border-t pt-3 text-xs" style={{ borderColor: 'var(--border-subtle)' }}>
                <span className="text-[10px] font-semibold uppercase tracking-wider mr-1" style={{ color: 'var(--text-muted)' }}>
                  Filters:
                </span>
                <select value={statusFilter} onChange={(e) => setStatusFilter(e.target.value)} className="input-themed px-2.5 py-1 text-xs">
                  <option value="">Status: All</option>
                  <option value="queued">queued</option>
                  <option value="processing">processing</option>
                  <option value="ready">ready</option>
                  <option value="failed">failed</option>
                </select>
                <select value={decisionFilter} onChange={(e) => setDecisionFilter(e.target.value)} className="input-themed px-2.5 py-1 text-xs">
                  <option value="">Decision: All</option>
                  <option value="approve">approve</option>
                  <option value="partial">partial</option>
                  <option value="reject">reject</option>
                  <option value="query">query</option>
                </select>
                <select value={typeFilter} onChange={(e) => setTypeFilter(e.target.value)} className="input-themed px-2.5 py-1 text-xs">
                  <option value="">Claim Type: All</option>
                  <option value="inpatient">Inpatient</option>
                  <option value="daycare">Day-care</option>
                </select>
                <select value={ruleFilter} onChange={(e) => setRuleFilter(e.target.value)} className="input-themed px-2.5 py-1 text-xs">
                  <option value="">Rule Version: All</option>
                  {availableRuleVersions.map((rv) => (
                    <option key={rv} value={rv}>{rv}</option>
                  ))}
                  {!availableRuleVersions.includes('v1') && <option value="v1">v1</option>}
                  {!availableRuleVersions.includes('v2') && <option value="v2">v2</option>}
                </select>
                <select value={networkFilter} onChange={(e) => setNetworkFilter(e.target.value)} className="input-themed px-2.5 py-1 text-xs">
                  <option value="">Network: All</option>
                  <option value="Network">Network</option>
                  <option value="Non-Network">Non-Network</option>
                  <option value="Unknown">Unknown</option>
                </select>

                <span className="font-mono-num ml-auto text-[11px]" style={{ color: 'var(--text-muted)' }}>
                  Showing <strong style={{ color: 'var(--text-primary)' }}>{visibleClaims.length}</strong> of {claims.length} claims
                </span>
              </div>

              {/* Active Filter Chips */}
              {(activeChips.length > 0 || queueMode !== 'all') && (
                <div className="flex flex-wrap items-center gap-1.5">
                  {activeChips.map((chip) => (
                    <button
                      key={chip.key}
                      type="button"
                      onClick={chip.clear}
                      className="inline-flex items-center gap-1.5 rounded-full border px-2.5 py-0.5 text-[11px] font-medium cursor-pointer"
                      style={{
                        backgroundColor: 'var(--accent-soft)',
                        borderColor: 'var(--accent-border)',
                        color: 'var(--accent-text)',
                      }}
                    >
                      <span>{chip.label}</span>
                      <span aria-hidden="true">✕</span>
                    </button>
                  ))}
                  <button
                    type="button"
                    onClick={clearAllFilters}
                    className="ml-1 text-[11px] font-semibold hover:underline cursor-pointer"
                    style={{ color: 'var(--danger-text)' }}
                  >
                    Clear all filters
                  </button>
                </div>
              )}
            </div>

            {error && (
              <div className="rounded-xl border px-3.5 py-2.5 text-sm" style={{ backgroundColor: 'var(--danger-soft)', borderColor: 'var(--danger-border)', color: 'var(--danger-text)' }}>
                {error}
              </div>
            )}

            {/* Claims Queue Table */}
            <div className="card-surface overflow-hidden">
              <div className="overflow-x-auto">
                <table className="min-w-full text-sm">
                  <thead style={{ backgroundColor: 'var(--bg-elevated)', borderBottom: '1px solid var(--border-subtle)' }}>
                    <tr>
                      <SortableTh label="Claim ID" sortKey="external_claim_id" sortState={qSort} onSort={toggleQSort} />
                      <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Policy</th>
                      <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Patient</th>
                      <SortableTh label="Type" sortKey="claim_type" sortState={qSort} onSort={toggleQSort} tooltip={TOOLTIP_CONTENT.daycare} />
                      <SortableTh label="Rule" sortKey="rule_version" sortState={qSort} onSort={toggleQSort} tooltip={TOOLTIP_CONTENT.ruleVersion} />
                      <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>
                        <span className="inline-flex items-center">Network <InfoTooltip {...TOOLTIP_CONTENT.nonNetwork} /></span>
                      </th>
                      <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Status</th>
                      <SortableTh label="Decision" sortKey="decision" sortState={qSort} onSort={toggleQSort} tooltip={TOOLTIP_CONTENT.query} />
                      <SortableTh label="Billed ₹" sortKey="billed_amount" sortState={qSort} onSort={toggleQSort} align="right" />
                      <SortableTh label="Payable ₹" sortKey="payable_amount" sortState={qSort} onSort={toggleQSort} align="right" />
                      <SortableTh label="Updated" sortKey="updated_at" sortState={qSort} onSort={toggleQSort} />
                      <th className="px-3.5 py-2.5 text-left text-[10px] font-semibold uppercase tracking-wider" style={{ color: 'var(--text-muted)' }}>Flags / SOAP</th>
                    </tr>
                  </thead>
                  <tbody>
                    {loading && visibleClaims.length === 0 ? (
                      <TableSkeleton rows={6} cols={12} />
                    ) : visibleClaims.length === 0 ? (
                      <tr>
                        <td colSpan={12} className="px-4 py-10 text-center text-xs" style={{ color: 'var(--text-muted)' }}>
                          No claims match your filters.{' '}
                          <button type="button" onClick={clearAllFilters} className="font-semibold underline cursor-pointer" style={{ color: 'var(--accent-text)' }}>
                            Clear all filters
                          </button>
                        </td>
                      </tr>
                    ) : (
                      visibleClaims.map((c) => {
                        const isDc = String(c.claim_type || '').toLowerCase() === 'daycare';
                        const netLbl = networkLabel(c);
                        return (
                          <tr
                            key={c.id}
                            onClick={() => setSelectedClaimId(c.id)}
                            className="cursor-pointer transition-colors"
                            style={{ borderBottom: '1px solid var(--border-subtle)' }}
                            onMouseEnter={(e) => { e.currentTarget.style.backgroundColor = 'var(--bg-hover)'; }}
                            onMouseLeave={(e) => { e.currentTarget.style.backgroundColor = 'transparent'; }}
                          >
                            <td className="font-mono-num px-3.5 py-2.5 text-xs font-semibold whitespace-nowrap" style={{ color: 'var(--accent-text)' }}>
                              <span className="inline-flex items-center gap-1">
                                {c.external_claim_id}
                                <CopyButton value={c.external_claim_id} label="Copy Claim ID" />
                              </span>
                            </td>
                            <td className="font-mono-num px-3.5 py-2.5 text-xs whitespace-nowrap" style={{ color: 'var(--text-secondary)' }}>
                              <span className="inline-flex items-center gap-1">
                                {c.policy_number}
                                <CopyButton value={c.policy_number} label="Copy Policy #" />
                              </span>
                            </td>
                            <td className="px-3.5 py-2.5 text-xs" style={{ color: 'var(--text-primary)' }}>
                              <div className="max-w-[160px] truncate font-medium">{c.patient_name || '—'}</div>
                            </td>
                            <td className="px-3.5 py-2.5">
                              <Badge tone={isDc ? 'violet' : 'slate'}>{claimTypeLabel(c.claim_type)}</Badge>
                            </td>
                            <td className="px-3.5 py-2.5">
                              <Badge tone={String(c.rule_version || '').includes('v2') ? 'violet' : 'slate'}>
                                {c.rule_version || 'v1'}
                              </Badge>
                            </td>
                            <td className="px-3.5 py-2.5">
                              <Badge dot tone={networkTone(netLbl)}>{netLbl}</Badge>
                            </td>
                            <td className="px-3.5 py-2.5">
                              <Badge dot tone={c.status === 'ready' ? 'green' : c.status === 'failed' ? 'red' : 'blue'}>{c.status}</Badge>
                            </td>
                            <td className="px-3.5 py-2.5">
                              {c.decision ? <Badge dot tone={decisionTone(c.decision)}>{c.decision}</Badge> : <span style={{ color: 'var(--text-faint)' }}>—</span>}
                            </td>
                            <td className="font-mono-num px-3.5 py-2.5 text-right text-xs whitespace-nowrap" style={{ color: 'var(--text-secondary)' }}>
                              {fmtMoney(c.billed_amount)}
                            </td>
                            <td className="font-mono-num px-3.5 py-2.5 text-right text-xs font-semibold whitespace-nowrap" style={{ color: 'var(--success-text)' }}>
                              {fmtMoney(c.payable_amount)}
                            </td>
                            <td className="px-3.5 py-2.5 text-[11px] whitespace-nowrap" style={{ color: 'var(--text-muted)' }}>
                              {c.updated_at || c.created_at ? new Date(c.updated_at || c.created_at).toLocaleDateString('en-IN', { day: '2-digit', month: 'short' }) : '—'}
                            </td>
                            <td className="px-3.5 py-2.5">
                              <div className="flex flex-wrap gap-1">
                                {c.fraud_flags?.length ? c.fraud_flags.map((f) => <Badge key={f} dot tone="red">{f}</Badge>) : null}
                                {c.soap_status && (
                                  <Badge tone={c.soap_status === 'synced' ? 'green' : c.soap_status === 'failed' ? 'red' : 'amber'}>
                                    {c.soap_status}
                                  </Badge>
                                )}
                                {!c.fraud_flags?.length && !c.soap_status && <span style={{ color: 'var(--text-faint)' }}>—</span>}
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

      {showUpload && (
        <UploadClaimModal
          onClose={() => setShowUpload(false)}
          onUploaded={() => {
            setShowUpload(false);
            loadQueue();
          }}
        />
      )}
    </div>
  );
}
