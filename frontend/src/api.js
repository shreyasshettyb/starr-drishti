const TOKEN_KEY = 'starr_token';
const USER_KEY = 'starr_user';

export function getToken() {
  return localStorage.getItem(TOKEN_KEY);
}

export function getStoredUser() {
  try {
    return JSON.parse(localStorage.getItem(USER_KEY) || 'null');
  } catch {
    return null;
  }
}

export function setAuth(token, user) {
  localStorage.setItem(TOKEN_KEY, token);
  localStorage.setItem(USER_KEY, JSON.stringify(user));
}

export function clearAuth() {
  localStorage.removeItem(TOKEN_KEY);
  localStorage.removeItem(USER_KEY);
}

async function apiFetch(path, options = {}) {
  const token = getToken();
  const headers = {
    ...(options.headers || {}),
  };
  if (token) {
    headers.Authorization = `Bearer ${token}`;
  }
  if (options.body && !(options.body instanceof FormData)) {
    headers['Content-Type'] = 'application/json';
  }
  const res = await fetch(path, { ...options, headers });
  if (res.status === 401 && path !== '/api/auth/login') {
    clearAuth();
    window.dispatchEvent(new Event('starr:unauthorized'));
  }
  return res;
}

export async function login(email, password) {
  const res = await apiFetch('/api/auth/login', {
    method: 'POST',
    body: JSON.stringify({ email, password }),
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Invalid email or password.');
  }
  const data = await res.json();
  const token = data.token || data.access_token;
  const user = {
    email: data.email || data.user?.email,
    display_name: data.display_name || data.user?.display_name,
    role: data.role || data.user?.role,
  };
  setAuth(token, user);
  return { token, user };
}

export async function listClaims({ status, decision, search } = {}) {
  const params = new URLSearchParams();
  if (status) params.set('status', status);
  if (decision) params.set('decision', decision);
  if (search) params.set('search', search);
  const qs = params.toString();
  const res = await apiFetch(`/api/claims${qs ? `?${qs}` : ''}`);
  if (!res.ok) throw new Error('Failed to load claims queue.');
  return res.json();
}

export async function getClaimDetail(id) {
  const res = await apiFetch(`/api/claims/${id}`);
  if (!res.ok) throw new Error('Failed to load claim detail.');
  return res.json();
}

export async function fetchDocumentBlob(claimId, docId) {
  const res = await apiFetch(`/api/claims/${claimId}/documents/${docId}/file`);
  if (!res.ok) throw new Error('Failed to load document file.');
  const blob = await res.blob();
  return { url: URL.createObjectURL(blob), type: blob.type };
}

export async function askClaimCopilot(claimId, message, history = []) {
  const res = await apiFetch(`/api/claims/${claimId}/chat`, {
    method: 'POST',
    body: JSON.stringify({ message, history }),
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Copilot is temporarily unavailable.');
  }
  return res.json();
}

export async function submitDecision(id, { decision, payable_amount, override_reason }) {
  const res = await apiFetch(`/api/claims/${id}/decision`, {
    method: 'POST',
    body: JSON.stringify({ decision, payable_amount, override_reason }),
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to save decision.');
  }
  return res.json();
}

export async function retrySoapSync(id) {
  const res = await apiFetch(`/api/claims/${id}/soap-retry`, {
    method: 'POST',
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to retry SOAP sync.');
  }
  return res.json();
}

export async function reconcileSoapSync(id) {
  const res = await apiFetch(`/api/claims/${id}/soap-reconcile`, {
    method: 'POST',
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to reconcile SOAP status.');
  }
  return res.json();
}

export async function uploadClaim(formData) {
  const res = await apiFetch('/api/claims', {
    method: 'POST',
    body: formData,
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to upload claim.');
  }
  return res.json();
}

export async function listEvalRuns(limit = 20) {
  const res = await apiFetch(`/api/evals/runs?limit=${limit}`);
  if (!res.ok) throw new Error('Failed to load eval runs.');
  return res.json();
}

export async function getTurnaroundMetrics() {
  const res = await apiFetch('/api/metrics/turnaround');
  if (!res.ok) throw new Error('Failed to load turnaround metrics.');
  return res.json();
}

export async function readjudicateClaim(id, { ruleVersion, forceOverride, force } = {}) {
  const params = new URLSearchParams();
  if (ruleVersion) params.set('ruleVersion', ruleVersion);
  if (forceOverride) params.set('forceOverride', 'true');
  if (force) params.set('force', 'true');
  const qs = params.toString();
  const res = await apiFetch(`/api/claims/${id}/readjudicate${qs ? `?${qs}` : ''}`, {
    method: 'POST',
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to re-adjudicate claim.');
  }
  return res.json();
}

export async function updateClaimNetwork(id, network) {
  const res = await apiFetch(`/api/claims/${id}/network`, {
    method: 'PATCH',
    body: JSON.stringify({ network }),
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to update hospital network status.');
  }
  return res.json();
}

export async function runEval({ ruleVersion, forceRuleVersion, dataset, notes, persist } = {}) {
  const params = new URLSearchParams();
  if (ruleVersion) params.set('ruleVersion', ruleVersion);
  if (forceRuleVersion) params.set('forceRuleVersion', forceRuleVersion);
  if (dataset) params.set('dataset', dataset);
  if (notes) params.set('notes', notes);
  if (persist) params.set('persist', 'true');
  const qs = params.toString();
  const res = await apiFetch(`/api/evals/run${qs ? `?${qs}` : ''}`, {
    method: 'POST',
  });
  if (!res.ok) {
    const err = await res.json().catch(() => ({}));
    throw new Error(err.error || 'Failed to trigger eval run.');
  }
  return res.json();
}
