import { Fragment, useEffect, useState, useCallback } from 'react';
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

function Badge({ children, tone = 'slate' }) {
  const tones = {
    slate: 'bg-slate-100 text-slate-700',
    green: 'bg-emerald-100 text-emerald-800',
    amber: 'bg-amber-100 text-amber-800',
    red: 'bg-rose-100 text-rose-800',
    blue: 'bg-sky-100 text-sky-800',
  };
  return (
    <span className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-medium ${tones[tone] || tones.slate}`}>
      {children}
    </span>
  );
}

function claimTypeLabel(t) {
  return String(t || '').toLowerCase() === 'daycare' ? 'Day-care' : 'Inpatient';
}

function decisionTone(d) {
  if (d === 'approve') return 'green';
  if (d === 'partial' || d === 'query') return 'amber';
  if (d === 'reject') return 'red';
  return 'slate';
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

function LoginScreen({ onLoggedIn }) {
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
    <div className="flex min-h-screen items-center justify-center bg-slate-100 p-4">
      <div className="w-full max-w-sm rounded-xl border border-slate-200 bg-white p-6 shadow-sm">
        <h1 className="text-xl font-semibold text-slate-900">StarrDrishti Workbench</h1>
        <p className="mt-1 text-sm text-slate-500">Sign in to review and adjudicate claims.</p>
        <form onSubmit={handleSubmit} className="mt-5 space-y-4">
          <div>
            <label className="block text-xs font-medium text-slate-700">Email</label>
            <input
              type="email"
              required
              value={email}
              onChange={(e) => setEmail(e.target.value)}
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm focus:border-sky-500 focus:outline-none"
              placeholder="officer@starr.local"
            />
          </div>
          <div>
            <label className="block text-xs font-medium text-slate-700">Password</label>
            <input
              type="password"
              required
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-2 text-sm focus:border-sky-500 focus:outline-none"
            />
          </div>
          {error && <p className="rounded-lg bg-rose-50 px-3 py-2 text-xs text-rose-700">{error}</p>}
          <button
            type="submit"
            disabled={busy}
            className="w-full rounded-lg bg-sky-600 px-4 py-2 text-sm font-medium text-white hover:bg-sky-700 disabled:opacity-50"
          >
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
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-900/40 p-4">
      <div className="w-full max-w-md rounded-xl border border-slate-200 bg-white p-5 shadow-lg">
        <div className="mb-3 flex items-center justify-between">
          <h3 className="text-base font-semibold text-slate-900">Upload New Claim</h3>
          <button onClick={onClose} className="text-sm text-slate-400 hover:text-slate-600">✕</button>
        </div>
        <form onSubmit={handleSubmit} className="space-y-3 text-sm">
          <div>
            <label className="block text-xs font-medium text-slate-700">Policy Number *</label>
            <input
              required
              value={policyNumber}
              onChange={(e) => setPolicyNumber(e.target.value)}
              placeholder="POL-001"
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5"
            />
          </div>
          <div>
            <label className="block text-xs font-medium text-slate-700">External Claim ID (optional)</label>
            <input
              value={externalClaimId}
              onChange={(e) => setExternalClaimId(e.target.value)}
              placeholder="Auto-generated if blank"
              className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5"
            />
          </div>
          <div className="grid grid-cols-2 gap-3">
            <div>
              <label className="block text-xs font-medium text-slate-700">Claim Type</label>
              <select
                value={claimType}
                onChange={(e) => setClaimType(e.target.value)}
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5"
              >
                <option value="inpatient">inpatient</option>
                <option value="daycare">daycare</option>
                <option value="cataract">cataract</option>
                <option value="accident">accident</option>
              </select>
            </div>
            <div className="flex items-end pb-1.5">
              <label className="flex items-center gap-2 text-xs text-slate-700">
                <input
                  type="checkbox"
                  checked={networkHospital}
                  onChange={(e) => setNetworkHospital(e.target.checked)}
                />
                Network hospital
              </label>
            </div>
          </div>
          <div>
            <label className="block text-xs font-medium text-slate-700">Documents (PDF / JPG / PNG) *</label>
            <input
              type="file"
              multiple
              accept=".pdf,.jpg,.jpeg,.png"
              onChange={(e) => setFiles(Array.from(e.target.files || []))}
              className="mt-1 w-full text-xs"
            />
          </div>
          {error && <div className="rounded-lg bg-rose-50 px-3 py-2 text-xs text-rose-700">{error}</div>}
          <div className="flex justify-end gap-2 pt-2">
            <button type="button" onClick={onClose} className="rounded-lg border border-slate-300 px-3 py-1.5 text-sm">
              Cancel
            </button>
            <button
              type="submit"
              disabled={busy}
              className="rounded-lg bg-sky-600 px-4 py-1.5 text-sm font-medium text-white hover:bg-sky-700 disabled:opacity-50"
            >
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
  const [error, setError] = useState('');
  const [msg, setMsg] = useState('');

  const loadRuns = useCallback(async () => {
    setError('');
    try {
      const data = await listEvalRuns(20);
      const list = Array.isArray(data) ? data : data.runs || [];
      setRuns(list);
      if (list.length > 0) {
        setSelectedRunId((prev) => (prev && list.some((r) => r.id === prev) ? prev : list[0].id));
      }
    } catch (err) {
      setError(err.message);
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

  const selectedRun = runs.find((r) => r.id === selectedRunId) || runs[0] || null;
  const perClaimResults = Array.isArray(selectedRun?.per_claim_results) ? selectedRun.per_claim_results : [];

  return (
    <div className="space-y-4">
      <form onSubmit={handleRun} className="flex flex-wrap items-end gap-3 rounded-xl border border-slate-200 bg-white p-4">
        <div>
          <label className="block text-xs font-medium text-slate-600">Dataset</label>
          <select
            value={dataset}
            onChange={(e) => setDataset(e.target.value)}
            className="mt-1 w-40 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm"
          >
            <option value="gold_set_20">gold_set_20</option>
            <option value="m7_eval_set">m7_eval_set</option>
          </select>
        </div>
        <div>
          <label className="block text-xs font-medium text-slate-600">Rule Mode</label>
          <select
            value={ruleMode}
            onChange={(e) => setRuleMode(e.target.value)}
            className="mt-1 w-52 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm"
          >
            <option value="auto">Auto (date-routed)</option>
            <option value="v1">Force v1 (Before baseline)</option>
          </select>
        </div>
        <div className="flex-1 min-w-[200px]">
          <label className="block text-xs font-medium text-slate-600">Notes</label>
          <input
            value={notes}
            onChange={(e) => setNotes(e.target.value)}
            placeholder="Optional run notes..."
            className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5 text-sm"
          />
        </div>
        <button
          type="submit"
          disabled={busy}
          className="rounded-lg border border-sky-600 bg-white px-4 py-1.5 text-sm font-medium text-sky-700 hover:bg-sky-50 disabled:opacity-50"
        >
          {busy ? 'Running…' : 'Run Dry-Run Eval'}
        </button>
        <button
          type="button"
          disabled={busy}
          onClick={() => triggerEval(true)}
          className="rounded-lg bg-sky-600 px-4 py-1.5 text-sm font-medium text-white hover:bg-sky-700 disabled:opacity-50"
        >
          {busy ? 'Running…' : 'Run Eval & Persist Updates'}
        </button>
        <button
          type="button"
          onClick={loadRuns}
          className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm hover:bg-slate-50"
        >
          Refresh
        </button>
      </form>

      {error && <div className="rounded-lg bg-rose-50 px-3 py-2 text-sm text-rose-700">{error}</div>}
      {msg && <div className="rounded-lg bg-emerald-50 px-3 py-2 text-sm text-emerald-700">{msg}</div>}

      <div className="overflow-x-auto rounded-xl border border-slate-200 bg-white">
        <table className="min-w-full divide-y divide-slate-200 text-sm">
          <thead className="bg-slate-50 text-left text-xs font-medium text-slate-600">
            <tr>
              <th className="px-4 py-2.5">Rule</th>
              <th className="px-4 py-2.5">Model</th>
              <th className="px-4 py-2.5 text-right">Claims</th>
              <th className="px-4 py-2.5 text-right">Field F1</th>
              <th className="px-4 py-2.5 text-right">Payable MAE</th>
              <th className="px-4 py-2.5 text-right">Exact %</th>
              <th className="px-4 py-2.5 text-right">Decision Acc</th>
              <th className="px-4 py-2.5 text-right">Avg ₹/Claim</th>
              <th className="px-4 py-2.5">Created</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-slate-100">
            {runs.length === 0 ? (
              <tr><td colSpan={9} className="px-4 py-8 text-center text-slate-400">No eval runs yet.</td></tr>
            ) : (
              runs.map((r) => (
                <tr
                  key={r.id || r.created_at}
                  onClick={() => setSelectedRunId(r.id)}
                  className={`cursor-pointer ${selectedRun?.id === r.id ? 'bg-sky-50' : 'hover:bg-slate-50'}`}
                >
                  <td className="px-4 py-2.5 font-medium">{r.rule_version}</td>
                  <td className="px-4 py-2.5 text-xs text-slate-600">{r.model_name || '—'}</td>
                  <td className="px-4 py-2.5 text-right">{r.claim_count ?? '—'}</td>
                  <td className="px-4 py-2.5 text-right">{r.field_f1 ?? '—'}</td>
                  <td className="px-4 py-2.5 text-right">{fmtMoney(r.payable_mae)}</td>
                  <td className="px-4 py-2.5 text-right">{r.exact_match_pct != null ? `${r.exact_match_pct}%` : '—'}</td>
                  <td className="px-4 py-2.5 text-right">{r.decision_accuracy ?? '—'}</td>
                  <td className="px-4 py-2.5 text-right">{fmtInrCost(r.avg_cost_inr)}</td>
                  <td className="px-4 py-2.5 text-xs text-slate-500">{r.created_at ? new Date(r.created_at).toLocaleString() : '—'}</td>
                </tr>
              ))
            )}
          </tbody>
        </table>
      </div>

      {selectedRun && (
        <div className="rounded-xl border border-slate-200 bg-white p-4">
          <div className="mb-2 text-xs font-semibold text-slate-700">Cost & Latency per Step — {selectedRun.rule_version}</div>
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-4">
            <div className="rounded-lg border border-slate-100 bg-slate-50 p-2.5">
              <div className="text-[11px] text-slate-500">Avg ₹/Claim</div>
              <div className="mt-0.5 text-sm font-semibold text-slate-900">{fmtInrCost(selectedRun.avg_cost_inr)}</div>
            </div>
            <div className="rounded-lg border border-slate-100 bg-slate-50 p-2.5">
              <div className="text-[11px] text-slate-500">Total Run Cost</div>
              <div className="mt-0.5 text-sm font-semibold text-slate-900">{fmtInrCost(selectedRun.total_cost_inr)}</div>
            </div>
            <div className="rounded-lg border border-slate-100 bg-slate-50 p-2.5">
              <div className="text-[11px] text-slate-500">P95 Total Latency</div>
              <div className="mt-0.5 text-sm font-semibold text-slate-900">{fmtMs(selectedRun.p95_total_ms)}</div>
            </div>
            <div className="rounded-lg border border-slate-100 bg-slate-50 p-2.5">
              <div className="text-[11px] text-slate-500">Evaluated Claims</div>
              <div className="mt-0.5 text-sm font-semibold text-slate-900">{selectedRun.claim_count ?? 0}</div>
            </div>
          </div>
          {selectedRun.avg_stage_timings_ms && Object.keys(selectedRun.avg_stage_timings_ms).length > 0 && (
            <div className="mt-3 flex flex-wrap gap-2">
              {Object.entries(selectedRun.avg_stage_timings_ms).map(([stage, ms]) => (
                <div key={stage} className="rounded-md border border-slate-200 bg-white px-2.5 py-1 text-xs">
                  <span className="text-slate-500">{stage}:</span>{' '}
                  <span className="font-medium text-slate-800">{fmtMs(ms)}</span>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {selectedRun && (
        <div className="overflow-x-auto rounded-xl border border-slate-200 bg-white">
          <div className="border-b border-slate-200 bg-slate-50 px-4 py-2.5 text-xs font-semibold text-slate-700">
            Per-Claim Breakdown — {selectedRun.rule_version} ({selectedRun.created_at ? new Date(selectedRun.created_at).toLocaleString() : '—'})
          </div>
          <table className="min-w-full divide-y divide-slate-200 text-xs">
            <thead className="bg-slate-50 text-left font-medium text-slate-600">
              <tr>
                <th className="px-4 py-2">Claim ID</th>
                <th className="px-4 py-2">Expected Decision</th>
                <th className="px-4 py-2">Actual Decision</th>
                <th className="px-4 py-2">Match</th>
                <th className="px-4 py-2 text-right">Expected Payable</th>
                <th className="px-4 py-2 text-right">Actual Payable</th>
                <th className="px-4 py-2 text-right">Abs Error</th>
                <th className="px-4 py-2 text-center">Exact</th>
                <th className="px-4 py-2 text-right">Fields</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-100">
              {perClaimResults.length === 0 ? (
                <tr><td colSpan={9} className="px-4 py-6 text-center text-slate-400">No per-claim results recorded for this run.</td></tr>
              ) : (
                perClaimResults.map((c) => (
                  <tr key={c.claim_id} className={c.exact_match ? '' : 'bg-rose-50/40'}>
                    <td className="px-4 py-2 font-medium text-slate-900">{c.claim_id}</td>
                    <td className="px-4 py-2"><Badge tone={decisionTone(c.expected_decision)}>{c.expected_decision}</Badge></td>
                    <td className="px-4 py-2">
                      {c.found ? <Badge tone={decisionTone(c.actual_decision)}>{c.actual_decision || '—'}</Badge> : <Badge tone="red">missing</Badge>}
                    </td>
                    <td className="px-4 py-2">
                      <Badge tone={c.decision_match ? 'green' : 'red'}>{c.decision_match ? 'yes' : 'no'}</Badge>
                    </td>
                    <td className="px-4 py-2 text-right">{fmtMoney(c.expected_payable)}</td>
                    <td className="px-4 py-2 text-right">{fmtMoney(c.actual_payable)}</td>
                    <td className="px-4 py-2 text-right">{fmtMoney(c.abs_error)}</td>
                    <td className="px-4 py-2 text-center">
                      <Badge tone={c.exact_match ? 'green' : 'amber'}>{c.exact_match ? 'exact' : 'diff'}</Badge>
                    </td>
                    <td className="px-4 py-2 text-right">{c.fields_matched}/{c.fields_total}</td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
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
      <div className="p-6">
        <button onClick={onBack} className="text-sm text-sky-600 hover:underline">← Back to queue</button>
        <p className="mt-4 text-sm text-slate-500">{error || 'Loading claim detail…'}</p>
      </div>
    );
  }

  const { claim, documents, pages = [], field_citations = {}, line_items, fraud_flags, audit_events, adjudications = [], soap_sync_record } = data;
  const fraudEvidence = Array.isArray(claim.fraud_evidence) ? claim.fraud_evidence : [];
  const activePage = pages.find((p) => p.document_id === selectedDocId && p.page_number === targetPage) || null;
  const hasDistinctOcrText =
    activePage &&
    activePage.raw_script_text &&
    activePage.english_text &&
    activePage.raw_script_text.trim() !== activePage.english_text.trim();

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

  return (
    <div className="space-y-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex items-center gap-3">
          <button onClick={onBack} className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm hover:bg-slate-50">
            ← Queue
          </button>
          <div>
            <h2 className="text-lg font-semibold text-slate-900">{claim.external_claim_id}</h2>
            <p className="text-xs text-slate-500">
              Policy: {claim.policy_number} · Rule: {claim.rule_version} · Decision v{claim.decision_version}
            </p>
          </div>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            onClick={() => handleReadjudicate()}
            disabled={readjudicating || claim.status === 'processing'}
            className={
              claim.status === 'failed'
                ? 'rounded-lg border border-amber-600 bg-white px-3 py-1 text-xs font-medium text-amber-700 hover:bg-amber-50 disabled:opacity-50'
                : 'rounded-lg border border-sky-600 bg-white px-3 py-1 text-xs font-medium text-sky-700 hover:bg-sky-50 disabled:opacity-50'
            }
          >
            {readjudicating
              ? (claim.status === 'failed' ? 'Retrying…' : 'Re-adjudicating…')
              : claim.status === 'processing'
                ? 'Processing…'
                : claim.status === 'failed'
                  ? 'Retry'
                  : 'Re-adjudicate'}
          </button>
          <Badge tone={claim.claim_type === 'daycare' ? 'blue' : 'slate'}>{claimTypeLabel(claim.claim_type)}</Badge>
          <Badge tone={claim.status === 'ready' ? 'green' : claim.status === 'failed' ? 'red' : 'blue'}>{claim.status}</Badge>
          {claim.decision && <Badge tone={decisionTone(claim.decision)}>{claim.decision}</Badge>}
          {fraud_flags?.length > 0 && fraud_flags.map((f) => <Badge key={f} tone="red">{f}</Badge>)}
        </div>
      </div>

      {error && <div className="rounded-lg bg-rose-50 px-3 py-2 text-sm text-rose-700">{error}</div>}
      {saveMsg && <div className="rounded-lg bg-emerald-50 px-3 py-2 text-sm text-emerald-700">{saveMsg}</div>}

      <div className="grid grid-cols-1 gap-4 lg:grid-cols-2">
        {/* Document Viewer */}
        <div className="rounded-xl border border-slate-200 bg-white p-4">
          <div className="mb-3 flex flex-wrap items-center gap-2">
            <h3 className="mr-auto text-sm font-semibold text-slate-900">Documents</h3>
            {documents.map((doc) => (
              <button
                key={doc.id}
                onClick={() => {
                  setSelectedDocId(doc.id);
                  setTargetPage(1);
                }}
                className={`rounded-md px-2.5 py-1 text-xs ${
                  selectedDocId === doc.id ? 'bg-sky-600 text-white' : 'bg-slate-100 text-slate-700 hover:bg-slate-200'
                }`}
              >
                {doc.original_filename}
              </button>
            ))}
          </div>
          <div className="h-[520px] overflow-hidden rounded-lg border border-slate-200 bg-slate-50">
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
              <div className="flex h-full items-center justify-center text-sm text-slate-400">
                No document preview available
              </div>
            )}
          </div>
          {hasDistinctOcrText && (
            <div className="mt-3 rounded-lg border border-slate-200 bg-slate-50 p-2.5 text-xs">
              <button
                type="button"
                onClick={() => setShowPageOcr((v) => !v)}
                className="flex w-full items-center justify-between font-medium text-slate-700"
              >
                <span>Extracted Page Text (Original / English) · p.{activePage.page_number} ({activePage.detected_language})</span>
                <span className="text-sky-600">{showPageOcr ? 'Hide' : 'Show'}</span>
              </button>
              {showPageOcr && (
                <div className="mt-2 grid grid-cols-1 gap-2 md:grid-cols-2">
                  <div>
                    <div className="mb-1 text-[11px] font-medium text-slate-500">Original Script</div>
                    <pre className="max-h-36 overflow-auto whitespace-pre-wrap rounded bg-white p-2 text-slate-700">
                      {activePage.raw_script_text}
                    </pre>
                  </div>
                  <div>
                    <div className="mb-1 text-[11px] font-medium text-slate-500">English Text</div>
                    <pre className="max-h-36 overflow-auto whitespace-pre-wrap rounded bg-white p-2 text-slate-700">
                      {activePage.english_text}
                    </pre>
                  </div>
                </div>
              )}
            </div>
          )}
        </div>

        {/* Decision + SOAP + Summary */}
        <div className="space-y-4">
          <div className="grid grid-cols-3 gap-3">
            <div className="rounded-xl border border-slate-200 bg-white p-3">
              <div className="text-xs text-slate-500">Billed</div>
              <div className="mt-1 text-base font-semibold">{fmtMoney(claim.billed_amount)}</div>
            </div>
            <div className="rounded-xl border border-slate-200 bg-white p-3">
              <div className="text-xs text-slate-500">Deducted</div>
              <div className="mt-1 text-base font-semibold text-rose-700">{fmtMoney(claim.deducted_amount)}</div>
            </div>
            <div className="rounded-xl border border-slate-200 bg-white p-3">
              <div className="text-xs text-slate-500">Payable</div>
              <div className="mt-1 text-base font-semibold text-emerald-700">{fmtMoney(claim.payable_amount)}</div>
            </div>
          </div>

          {claim.decision_reason && (
            <div className="rounded-xl border border-sky-200 bg-sky-50/70 p-3">
              <div className="text-xs font-semibold text-sky-900">Decision Reason</div>
              <p className="mt-1 text-xs text-sky-800">{claim.decision_reason}</p>
            </div>
          )}

          {claim.extracted_fields && (
            <div className="rounded-xl border border-slate-200 bg-white p-3">
              <div className="mb-2 text-xs font-semibold text-slate-800">Extracted Fields (click to jump to source)</div>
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
                    <div key={key} className="flex flex-col rounded-lg border border-slate-100 bg-slate-50 px-2.5 py-1.5">
                      <span className="text-[11px] text-slate-500">{label}</span>
                      <div className="flex flex-wrap items-center justify-between gap-1">
                        <span className="font-medium text-slate-900">{String(value)}</span>
                        {cite && (
                          <button
                            type="button"
                            onClick={() => handleJumpToFieldCitation(cite)}
                            className="text-[11px] text-sky-600 hover:underline"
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

          {(() => {
            const effNet = claim.effective_network_hospital ?? claim.network_hospital;
            const isUnknown = effNet === null || effNet === undefined;
            const isNet = effNet === true;
            return (
              <div className={`rounded-xl border p-3 ${isUnknown ? 'border-amber-300 bg-amber-50' : 'border-slate-200 bg-white'}`}>
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <div>
                    <div className="text-xs font-semibold text-slate-800">Hospital Network Status</div>
                    <div className="mt-1 flex items-center gap-2 text-xs">
                      <Badge tone={isUnknown ? 'amber' : isNet ? 'green' : 'red'}>
                        {isUnknown ? 'Unknown' : isNet ? 'Network' : 'Non-Network'}
                      </Badge>
                      {claim.extracted_fields?.hospital_name && (
                        <span className="text-slate-500">{claim.extracted_fields.hospital_name}</span>
                      )}
                    </div>
                  </div>
                  <div className="flex items-center gap-2">
                    <button
                      type="button"
                      disabled={updatingNetwork || claim.status === 'processing'}
                      onClick={() => handleSetNetwork(true)}
                      className={`rounded-lg px-3 py-1 text-xs font-medium disabled:opacity-50 ${
                        isNet
                          ? 'bg-emerald-600 text-white'
                          : isUnknown
                            ? 'border border-emerald-600 bg-white text-emerald-700 hover:bg-emerald-50'
                            : 'border border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                      }`}
                    >
                      Network
                    </button>
                    <button
                      type="button"
                      disabled={updatingNetwork || claim.status === 'processing'}
                      onClick={() => handleSetNetwork(false)}
                      className={`rounded-lg px-3 py-1 text-xs font-medium disabled:opacity-50 ${
                        effNet === false
                          ? 'bg-rose-600 text-white'
                          : isUnknown
                            ? 'border border-rose-600 bg-white text-rose-700 hover:bg-rose-50'
                            : 'border border-slate-300 bg-white text-slate-700 hover:bg-slate-50'
                      }`}
                    >
                      Non-Network
                    </button>
                  </div>
                </div>
                {isUnknown && (
                  <p className="mt-2 text-xs text-amber-800">
                    Network status is unknown. Select Network or Non-Network to re-adjudicate this claim.
                  </p>
                )}
              </div>
            );
          })()}

          <form onSubmit={handleSaveDecision} className="rounded-xl border border-slate-200 bg-white p-4 space-y-3">
            <h3 className="text-sm font-semibold text-slate-900">Officer Decision</h3>
            <div className="grid grid-cols-2 gap-3">
              <div>
                <label className="block text-xs font-medium text-slate-600">Decision</label>
                <select
                  value={decision}
                  onChange={(e) => setDecision(e.target.value)}
                  className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5 text-sm"
                >
                  <option value="approve">approve</option>
                  <option value="partial">partial</option>
                  <option value="reject">reject</option>
                  <option value="query">query</option>
                </select>
              </div>
              <div>
                <label className="block text-xs font-medium text-slate-600">Payable Amount (INR)</label>
                <input
                  type="number"
                  step="0.01"
                  min="0"
                  value={payable}
                  onChange={(e) => setPayable(e.target.value)}
                  className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5 text-sm"
                />
              </div>
            </div>
            <div>
              <label className="block text-xs font-medium text-slate-600">
                Override Reason (required when changing decision or payable)
              </label>
              <input
                type="text"
                value={overrideReason}
                onChange={(e) => setOverrideReason(e.target.value)}
                placeholder="Reason for adjustment..."
                className="mt-1 w-full rounded-lg border border-slate-300 px-3 py-1.5 text-sm"
              />
            </div>
            <div className="flex flex-wrap items-center justify-between gap-2">
              <button
                type="submit"
                disabled={saving}
                className="rounded-lg bg-sky-600 px-4 py-1.5 text-sm font-medium text-white hover:bg-sky-700 disabled:opacity-50"
              >
                {saving ? 'Saving…' : 'Save Decision'}
              </button>
              <div className="flex items-center gap-2 text-xs">
                {soap_sync_record && (
                  <>
                    <span className="text-slate-500">SOAP:</span>
                    <Badge tone={soap_sync_record.soap_status === 'synced' ? 'green' : soap_sync_record.soap_status === 'failed' ? 'red' : 'amber'}>
                      {soap_sync_record.soap_status}
                    </Badge>
                    {soap_sync_record.soap_status === 'failed' && (
                      <button
                        type="button"
                        onClick={handleSoapRetry}
                        className="rounded bg-amber-600 px-2 py-1 font-medium text-white hover:bg-amber-700"
                      >
                        Retry SOAP
                      </button>
                    )}
                  </>
                )}
                <button
                  type="button"
                  onClick={handleSoapReconcile}
                  className="rounded border border-slate-300 bg-white px-2 py-1 font-medium text-slate-700 hover:bg-slate-50"
                >
                  Reconcile
                </button>
              </div>
            </div>
          </form>

          {/* Fraud Evidence */}
          {fraudEvidence.length > 0 && (
            <div className="rounded-xl border border-rose-200 bg-rose-50/60 p-4">
              <h3 className="mb-2 text-sm font-semibold text-rose-900">Fraud Evidence</h3>
              <pre className="max-h-40 overflow-auto text-xs text-rose-800">
                {JSON.stringify(fraudEvidence, null, 2)}
              </pre>
            </div>
          )}

          {/* Audit Events */}
          <div className="rounded-xl border border-slate-200 bg-white p-4">
            <h3 className="mb-2 text-sm font-semibold text-slate-900">Audit Trail</h3>
            <div className="max-h-48 space-y-2 overflow-y-auto text-xs">
              {audit_events.length === 0 ? (
                <p className="text-slate-400">No audit events yet.</p>
              ) : (
                audit_events.map((ev) => (
                  <div key={ev.id} className="rounded-lg border border-slate-100 bg-slate-50 p-2">
                    <div className="flex justify-between font-medium text-slate-800">
                      <span>{ev.event_type}</span>
                      <span className="text-slate-400">{new Date(ev.created_at).toLocaleString()}</span>
                    </div>
                    <div className="text-slate-500">by {ev.actor_label} ({ev.actor_type})</div>
                  </div>
                ))
              )}
            </div>
          </div>

          {/* Grounded Claim Copilot */}
          <div className="rounded-xl border border-indigo-200 bg-white">
            <button
              type="button"
              onClick={() => setCopilotOpen((v) => !v)}
              className="flex w-full items-center justify-between px-4 py-3 text-left"
            >
              <div>
                <div className="text-sm font-semibold text-slate-900">Ask Drishti — Grounded Claim Copilot</div>
                <div className="text-[11px] text-slate-500">
                  Grounded strictly on this claim&apos;s documents &amp; {claim.rule_version} policy clauses · Read-only
                </div>
              </div>
              <span className="rounded-md bg-indigo-50 px-2 py-0.5 text-xs font-medium text-indigo-700">
                {copilotOpen ? 'Collapse' : 'Open'}
              </span>
            </button>

            {copilotOpen && (
              <div className="border-t border-indigo-100 p-4 space-y-3">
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
                      className="rounded-full border border-indigo-200 bg-indigo-50/70 px-2.5 py-1 text-[11px] font-medium text-indigo-800 hover:bg-indigo-100 disabled:opacity-50"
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
                        className={`rounded-lg p-2.5 text-xs ${
                          msg.role === 'user'
                            ? 'ml-8 bg-slate-100 text-slate-900'
                            : 'mr-2 border border-slate-200 bg-slate-50 text-slate-800'
                        }`}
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
                                className="inline-flex items-center rounded-md border border-sky-200 bg-sky-50 px-2 py-0.5 text-[11px] font-medium text-sky-800 hover:bg-sky-100"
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
                                className="rounded border border-indigo-100 bg-indigo-50/70 px-2 py-1 text-[11px]"
                              >
                                <span className="font-semibold text-indigo-900">{pc.clause}</span>
                                {pc.title && <span className="text-indigo-800"> · {pc.title}</span>}
                                {pc.relevance && <div className="mt-0.5 text-indigo-700">{pc.relevance}</div>}
                              </div>
                            ))}
                          </div>
                        )}

                        {msg.role === 'assistant' && (
                          <div className="mt-1.5 text-[10px] text-slate-400">
                            {msg.tokens_in} / {msg.tokens_out} tokens · {fmtInrCost(msg.estimated_cost_inr)}
                          </div>
                        )}
                      </div>
                    ))}
                  </div>
                )}

                {chatError && (
                  <div className="rounded-lg bg-rose-50 px-2.5 py-1.5 text-xs text-rose-700">{chatError}</div>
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
                    className="flex-1 rounded-lg border border-slate-300 px-3 py-1.5 text-xs focus:border-indigo-500 focus:outline-none"
                  />
                  <button
                    type="submit"
                    disabled={chatBusy || !chatInput.trim()}
                    className="rounded-lg bg-indigo-600 px-3 py-1.5 text-xs font-medium text-white hover:bg-indigo-700 disabled:opacity-50"
                  >
                    {chatBusy ? 'Asking…' : 'Ask'}
                  </button>
                </form>
              </div>
            )}
          </div>
        </div>
      </div>

      {/* Bottom Tabbed Panel: Line Items / Extracted Pages / Adjudication Snapshots */}
      <div className="rounded-xl border border-slate-200 bg-white p-4">
        <div className="mb-3 flex gap-2 border-b border-slate-200 pb-2 text-sm">
          {[
            ['line_items', `Line Items (${line_items.length})`],
            ['pages', `Extracted Pages (${pages.length})`],
            ['snapshots', `Adjudication Versions (${adjudications.length})`],
          ].map(([key, label]) => (
            <button
              key={key}
              onClick={() => setActiveTab(key)}
              className={`rounded-md px-3 py-1 text-xs font-medium ${
                activeTab === key ? 'bg-sky-600 text-white' : 'text-slate-600 hover:bg-slate-100'
              }`}
            >
              {label}
            </button>
          ))}
        </div>

        {activeTab === 'line_items' && (
          <div className="overflow-x-auto">
            <table className="min-w-full divide-y divide-slate-200 text-sm">
              <thead className="bg-slate-50 text-left text-xs font-medium text-slate-600">
                <tr>
                  <th className="px-3 py-2">Description</th>
                  <th className="px-3 py-2">Category</th>
                  <th className="px-3 py-2">Source</th>
                  <th className="px-3 py-2 text-right">Billed</th>
                  <th className="px-3 py-2 text-right">Deducted</th>
                  <th className="px-3 py-2 text-right">Payable</th>
                  <th className="px-3 py-2">Rule / Citation</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {line_items.map((li) => (
                  <Fragment key={li.id}>
                    <tr className="hover:bg-slate-50">
                      <td className="px-3 py-2">{li.description}</td>
                      <td className="px-3 py-2 text-xs text-slate-600">{li.charge_category}</td>
                      <td className="px-3 py-2 text-xs text-slate-500">
                        {findDocumentForCitation(li) ? (
                          <button
                            type="button"
                            onClick={() => handleJumpToCitation(li)}
                            className="text-sky-600 hover:underline text-left"
                          >
                            {li.document_filename || 'View'} p.{li.source_page || 1}
                          </button>
                        ) : (
                          <span>{li.document_filename || '—'} p.{li.source_page}</span>
                        )}
                      </td>
                      <td className="px-3 py-2 text-right">{fmtMoney(li.billed_amount)}</td>
                      <td className="px-3 py-2 text-right text-rose-700">{fmtMoney(li.deducted_amount)}</td>
                      <td className="px-3 py-2 text-right text-emerald-700">{fmtMoney(li.payable_amount)}</td>
                      <td className="px-3 py-2 text-xs">
                        <div className="flex flex-col items-start gap-1">
                          {(li.policy_citation?.clause || li.rule_trace_json?.policy_clause) && (
                            <span className="inline-flex items-center rounded bg-indigo-50 px-1.5 py-0.5 text-[11px] font-medium text-indigo-700">
                              {li.policy_citation?.clause || li.rule_trace_json?.policy_clause}
                              {(li.policy_citation?.summary || li.rule_trace_json?.policy_rule_summary)
                                ? ` — ${li.policy_citation?.summary || li.rule_trace_json?.policy_rule_summary}`
                                : ''}
                            </span>
                          )}
                          <button
                            onClick={() => setExpandedRule(expandedRule === li.id ? null : li.id)}
                            className="text-sky-600 hover:underline"
                          >
                            {li.deduction_rule_code || 'trace'}
                          </button>
                        </div>
                      </td>
                    </tr>
                    {expandedRule === li.id && (
                      <tr>
                        <td colSpan={7} className="bg-slate-50 px-3 py-2 space-y-2">
                          <div>
                            <div className="text-[11px] font-semibold uppercase text-slate-500">Rule Trace</div>
                            <pre className="overflow-x-auto text-xs text-slate-700">
                              {JSON.stringify(li.rule_trace_json, null, 2)}
                            </pre>
                          </div>
                          {li.policy_citation && (
                            <div>
                              <div className="text-[11px] font-semibold uppercase text-slate-500">Verified Policy Citation</div>
                              <pre className="overflow-x-auto text-xs text-emerald-800">
                                {JSON.stringify(li.policy_citation, null, 2)}
                              </pre>
                            </div>
                          )}
                        </td>
                      </tr>
                    )}
                  </Fragment>
                ))}
              </tbody>
            </table>
          </div>
        )}

        {activeTab === 'pages' && (
          <div className="space-y-3">
            {pages.length === 0 ? (
              <p className="text-sm text-slate-400">No extracted pages yet.</p>
            ) : (
              pages.map((p) => (
                <div key={p.id} className="rounded-lg border border-slate-200 p-3 text-xs">
                  <div className="mb-2 flex flex-wrap items-center gap-2">
                    <span className="font-semibold text-slate-900">Page {p.page_number}</span>
                    <Badge tone="blue">{p.page_type}</Badge>
                    <Badge tone="slate">lang: {p.detected_language}</Badge>
                    {p.is_handwritten && <Badge tone="amber">handwritten</Badge>}
                    {p.confidence != null && <span className="text-slate-400">conf: {p.confidence}</span>}
                  </div>
                  <div className="grid grid-cols-1 gap-3 md:grid-cols-2">
                    <div>
                      <div className="mb-1 font-medium text-slate-600">Raw Script Text</div>
                      <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded bg-slate-50 p-2 text-slate-700">
                        {p.raw_script_text || '—'}
                      </pre>
                    </div>
                    <div>
                      <div className="mb-1 font-medium text-slate-600">English Translation</div>
                      <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded bg-slate-50 p-2 text-slate-700">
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
            <table className="min-w-full divide-y divide-slate-200 text-sm">
              <thead className="bg-slate-50 text-left text-xs font-medium text-slate-600">
                <tr>
                  <th className="px-3 py-2">Version</th>
                  <th className="px-3 py-2">Rule</th>
                  <th className="px-3 py-2">Decision</th>
                  <th className="px-3 py-2 text-right">Billed</th>
                  <th className="px-3 py-2 text-right">Deducted</th>
                  <th className="px-3 py-2 text-right">Payable</th>
                  <th className="px-3 py-2">Fraud Flags</th>
                  <th className="px-3 py-2">Created</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {adjudications.length === 0 ? (
                  <tr><td colSpan={8} className="px-3 py-6 text-center text-slate-400">No adjudication snapshots yet.</td></tr>
                ) : (
                  adjudications.map((a) => (
                    <tr key={a.id}>
                      <td className="px-3 py-2 font-medium">v{a.decision_version}</td>
                      <td className="px-3 py-2">{a.rule_version}</td>
                      <td className="px-3 py-2"><Badge tone={decisionTone(a.decision)}>{a.decision}</Badge></td>
                      <td className="px-3 py-2 text-right">{fmtMoney(a.billed_amount)}</td>
                      <td className="px-3 py-2 text-right text-rose-700">{fmtMoney(a.deducted_amount)}</td>
                      <td className="px-3 py-2 text-right text-emerald-700">{fmtMoney(a.payable_amount)}</td>
                      <td className="px-3 py-2">
                        <div className="flex flex-wrap gap-1">
                          {a.fraud_flags?.length ? a.fraud_flags.map((f) => <Badge key={f} tone="red">{f}</Badge>) : '—'}
                        </div>
                      </td>
                      <td className="px-3 py-2 text-xs text-slate-500">{new Date(a.created_at).toLocaleString()}</td>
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
  const [user, setUser] = useState(() => (getToken() ? getStoredUser() : null));
  const [topTab, setTopTab] = useState('claims');
  const [claims, setClaims] = useState([]);
  const [metrics, setMetrics] = useState(null);
  const [queueMode, setQueueMode] = useState('all');
  const [statusFilter, setStatusFilter] = useState('');
  const [decisionFilter, setDecisionFilter] = useState('');
  const [search, setSearch] = useState('');
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [selectedClaimId, setSelectedClaimId] = useState(null);
  const [showUpload, setShowUpload] = useState(false);

  useEffect(() => {
    const onUnauthorized = () => {
      setUser(null);
      setSelectedClaimId(null);
    };
    window.addEventListener('starr:unauthorized', onUnauthorized);
    return () => window.removeEventListener('starr:unauthorized', onUnauthorized);
  }, []);

  const loadQueue = useCallback(async () => {
    if (!user) return;
    setLoading(true);
    setError('');
    try {
      const [items, turnaround] = await Promise.all([
        listClaims({ status: statusFilter, decision: decisionFilter, search }),
        getTurnaroundMetrics().catch(() => null),
      ]);
      setClaims(items);
      if (turnaround) setMetrics(turnaround);
    } catch (err) {
      setError(err.message);
    } finally {
      setLoading(false);
    }
  }, [user, statusFilter, decisionFilter, search]);

  const visibleClaims = queueMode === 'needs_action'
    ? claims.filter((c) =>
        c.status === 'failed' ||
        c.decision === 'query' ||
        (Array.isArray(c.fraud_flags) && c.fraud_flags.length > 0) ||
        (c.network_hospital === null && c.status === 'ready')
      )
    : claims;

  useEffect(() => {
    if (topTab === 'claims') {
      loadQueue();
    }
  }, [topTab, loadQueue]);

  if (!user) {
    return <LoginScreen onLoggedIn={(u) => setUser(u)} />;
  }

  return (
    <div className="min-h-screen bg-slate-50">
      <header className="border-b border-slate-200 bg-white">
        <div className="mx-auto flex max-w-7xl items-center justify-between px-4 py-3">
          <div className="flex items-center gap-6">
            <button
              onClick={() => {
                setTopTab('claims');
                setSelectedClaimId(null);
              }}
              className="text-base font-semibold text-slate-900"
            >
              StarrDrishti <span className="font-normal text-slate-500">Officer Workbench</span>
            </button>
            <nav className="flex gap-1 text-sm">
              <button
                onClick={() => {
                  setTopTab('claims');
                  setSelectedClaimId(null);
                }}
                className={`rounded-md px-3 py-1 ${topTab === 'claims' ? 'bg-slate-100 font-medium text-slate-900' : 'text-slate-600 hover:bg-slate-50'}`}
              >
                Claims Queue
              </button>
              <button
                onClick={() => setTopTab('evals')}
                className={`rounded-md px-3 py-1 ${topTab === 'evals' ? 'bg-slate-100 font-medium text-slate-900' : 'text-slate-600 hover:bg-slate-50'}`}
              >
                Evals
              </button>
            </nav>
          </div>
          <div className="flex items-center gap-3 text-xs">
            <span className="text-slate-600">
              {user.display_name || user.email} <Badge tone="blue">{user.role}</Badge>
            </span>
            <button
              onClick={() => {
                clearAuth();
                setUser(null);
                setSelectedClaimId(null);
              }}
              className="rounded-md border border-slate-300 px-2.5 py-1 text-slate-700 hover:bg-slate-50"
            >
              Sign out
            </button>
          </div>
        </div>
      </header>

      <main className="mx-auto max-w-7xl p-4">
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
            {metrics && (
              <div className="grid grid-cols-2 gap-3 sm:grid-cols-3 lg:grid-cols-6">
                <div className="rounded-xl border border-slate-200 bg-white p-3">
                  <div className="text-[11px] text-slate-500">Avg AI TAT</div>
                  <div className="mt-0.5 text-sm font-semibold text-slate-900">{fmtMs(metrics.avg_ai_processing_ms)}</div>
                </div>
                <div className="rounded-xl border border-slate-200 bg-white p-3">
                  <div className="text-[11px] text-slate-500">P95 AI TAT</div>
                  <div className="mt-0.5 text-sm font-semibold text-slate-900">{fmtMs(metrics.p95_ai_processing_ms)}</div>
                </div>
                <div className="rounded-xl border border-slate-200 bg-white p-3">
                  <div className="text-[11px] text-slate-500">Avg Review TAT</div>
                  <div className="mt-0.5 text-sm font-semibold text-slate-900">{metrics.reviewed_claims > 0 ? fmtMs(metrics.avg_officer_review_ms) : '—'}</div>
                </div>
                <div className="rounded-xl border border-slate-200 bg-white p-3">
                  <div className="text-[11px] text-slate-500">STP %</div>
                  <div className="mt-0.5 text-sm font-semibold text-emerald-700">{metrics.stp_rate_pct}%</div>
                </div>
                <div className="rounded-xl border border-slate-200 bg-white p-3">
                  <div className="text-[11px] text-slate-500">Override %</div>
                  <div className="mt-0.5 text-sm font-semibold text-amber-700">{metrics.override_rate_pct}%</div>
                </div>
                <div className="rounded-xl border border-slate-200 bg-white p-3">
                  <div className="text-[11px] text-slate-500">Avg ₹/Claim</div>
                  <div className="mt-0.5 text-sm font-semibold text-slate-900">{fmtInrCost(metrics.avg_cost_inr_per_claim)}</div>
                </div>
              </div>
            )}

            <div className="flex flex-wrap items-center gap-2">
              <div className="flex items-center rounded-lg border border-slate-300 bg-white p-0.5 text-xs">
                <button
                  type="button"
                  onClick={() => setQueueMode('all')}
                  className={`rounded-md px-2.5 py-1 font-medium ${queueMode === 'all' ? 'bg-slate-900 text-white' : 'text-slate-600 hover:bg-slate-100'}`}
                >
                  All Claims ({metrics?.total_claims ?? claims.length})
                </button>
                <button
                  type="button"
                  onClick={() => setQueueMode('needs_action')}
                  className={`rounded-md px-2.5 py-1 font-medium ${queueMode === 'needs_action' ? 'bg-amber-600 text-white' : 'text-slate-600 hover:bg-slate-100'}`}
                >
                  Needs Action ({metrics?.needs_action_count ?? 0})
                </button>
              </div>
              <input
                type="text"
                placeholder="Search claim ID, policy, or patient..."
                value={search}
                onChange={(e) => setSearch(e.target.value)}
                className="w-64 rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm"
              />
              <select
                value={statusFilter}
                onChange={(e) => setStatusFilter(e.target.value)}
                className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm"
              >
                <option value="">All statuses</option>
                <option value="queued">queued</option>
                <option value="processing">processing</option>
                <option value="ready">ready</option>
                <option value="failed">failed</option>
              </select>
              <select
                value={decisionFilter}
                onChange={(e) => setDecisionFilter(e.target.value)}
                className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm"
              >
                <option value="">All decisions</option>
                <option value="approve">approve</option>
                <option value="partial">partial</option>
                <option value="reject">reject</option>
                <option value="query">query</option>
              </select>
              <button
                onClick={loadQueue}
                className="rounded-lg border border-slate-300 bg-white px-3 py-1.5 text-sm hover:bg-slate-50"
              >
                Refresh
              </button>
              <button
                onClick={() => setShowUpload(true)}
                className="ml-auto rounded-lg bg-sky-600 px-3.5 py-1.5 text-sm font-medium text-white hover:bg-sky-700"
              >
                + Upload Claim
              </button>
            </div>

            {error && <div className="rounded-lg bg-rose-50 px-3 py-2 text-sm text-rose-700">{error}</div>}

            <div className="overflow-x-auto rounded-xl border border-slate-200 bg-white">
              <table className="min-w-full divide-y divide-slate-200 text-sm">
                <thead className="bg-slate-50 text-left text-xs font-medium text-slate-600">
                  <tr>
                    <th className="px-4 py-2.5">Claim ID</th>
                    <th className="px-4 py-2.5">Policy</th>
                    <th className="px-4 py-2.5">Patient</th>
                    <th className="px-4 py-2.5">Type</th>
                    <th className="px-4 py-2.5">Status</th>
                    <th className="px-4 py-2.5">Decision</th>
                    <th className="px-4 py-2.5 text-right">Billed</th>
                    <th className="px-4 py-2.5 text-right">Payable</th>
                    <th className="px-4 py-2.5">Fraud Flags</th>
                    <th className="px-4 py-2.5">SOAP</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-100">
                  {loading && visibleClaims.length === 0 ? (
                    <tr><td colSpan={10} className="px-4 py-8 text-center text-slate-400">Loading…</td></tr>
                  ) : visibleClaims.length === 0 ? (
                    <tr><td colSpan={10} className="px-4 py-8 text-center text-slate-400">No claims found.</td></tr>
                  ) : (
                    visibleClaims.map((c) => (
                      <tr
                        key={c.id}
                        onClick={() => setSelectedClaimId(c.id)}
                        className="cursor-pointer hover:bg-sky-50/50"
                      >
                        <td className="px-4 py-2.5 font-medium text-sky-700">{c.external_claim_id}</td>
                        <td className="px-4 py-2.5 text-slate-600">{c.policy_number}</td>
                        <td className="px-4 py-2.5 text-slate-700">{c.patient_name || '—'}</td>
                        <td className="px-4 py-2.5">
                          <Badge tone={c.claim_type === 'daycare' ? 'blue' : 'slate'}>{claimTypeLabel(c.claim_type)}</Badge>
                        </td>
                        <td className="px-4 py-2.5">
                          <Badge tone={c.status === 'ready' ? 'green' : c.status === 'failed' ? 'red' : 'blue'}>{c.status}</Badge>
                        </td>
                        <td className="px-4 py-2.5">
                          {c.decision ? <Badge tone={decisionTone(c.decision)}>{c.decision}</Badge> : '—'}
                        </td>
                        <td className="px-4 py-2.5 text-right">{fmtMoney(c.billed_amount)}</td>
                        <td className="px-4 py-2.5 text-right">{fmtMoney(c.payable_amount)}</td>
                        <td className="px-4 py-2.5">
                          <div className="flex flex-wrap gap-1">
                            {c.fraud_flags?.length ? c.fraud_flags.map((f) => <Badge key={f} tone="red">{f}</Badge>) : '—'}
                          </div>
                        </td>
                        <td className="px-4 py-2.5">
                          {c.soap_status ? (
                            <Badge tone={c.soap_status === 'synced' ? 'green' : c.soap_status === 'failed' ? 'red' : 'amber'}>
                              {c.soap_status}
                            </Badge>
                          ) : '—'}
                        </td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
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
