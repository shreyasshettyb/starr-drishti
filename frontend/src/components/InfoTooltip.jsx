import { useEffect, useId, useRef, useState } from 'react';
import { createPortal } from 'react-dom';

export function InfoTooltip({ title, meaning, example, className = '' }) {
  const [open, setOpen] = useState(false);
  const [pos, setPos] = useState({ top: 0, left: 0, placement: 'top' });
  const triggerRef = useRef(null);
  const popoverRef = useRef(null);
  const id = useId();

  useEffect(() => {
    if (!open || !triggerRef.current) return;

    function updatePosition() {
      const trigger = triggerRef.current;
      if (!trigger) return;
      const rect = trigger.getBoundingClientRect();
      const popWidth = 280;
      const popHeight = popoverRef.current?.offsetHeight || 128;
      const pad = 12;

      let placement = 'top';
      let top = rect.top - popHeight - 8;
      if (top < pad) {
        placement = 'bottom';
        top = rect.bottom + 8;
      }
      if (top + popHeight > window.innerHeight - pad) {
        top = Math.max(pad, window.innerHeight - popHeight - pad);
      }

      let left = rect.left + rect.width / 2 - popWidth / 2;
      if (left < pad) left = pad;
      if (left + popWidth > window.innerWidth - pad) {
        left = Math.max(pad, window.innerWidth - popWidth - pad);
      }

      setPos({ top, left, placement });
    }

    updatePosition();
    const raf = requestAnimationFrame(updatePosition);
    window.addEventListener('scroll', updatePosition, true);
    window.addEventListener('resize', updatePosition);
    return () => {
      cancelAnimationFrame(raf);
      window.removeEventListener('scroll', updatePosition, true);
      window.removeEventListener('resize', updatePosition);
    };
  }, [open]);

  return (
    <span className={`inline-flex items-center align-middle ${className}`}>
      <button
        ref={triggerRef}
        type="button"
        aria-label={`Info about ${title}`}
        aria-describedby={open ? id : undefined}
        onClick={(e) => {
          e.stopPropagation();
          setOpen((v) => !v);
        }}
        onMouseEnter={() => setOpen(true)}
        onMouseLeave={() => setOpen(false)}
        onFocus={() => setOpen(true)}
        onBlur={() => setOpen(false)}
        onKeyDown={(e) => {
          if (e.key === 'Escape') setOpen(false);
        }}
        className="ml-1 inline-flex h-4 w-4 shrink-0 items-center justify-center rounded-full border text-[10px] font-bold leading-none transition-colors focus:outline-none focus-visible:ring-2"
        style={{
          borderColor: open ? 'var(--accent-border)' : 'var(--border-strong)',
          backgroundColor: open ? 'var(--accent-soft)' : 'transparent',
          color: open ? 'var(--accent-text)' : 'var(--text-muted)',
        }}
      >
        ?
      </button>
      {open &&
        createPortal(
          <div
            ref={popoverRef}
            id={id}
            role="tooltip"
            style={{
              position: 'fixed',
              top: `${pos.top}px`,
              left: `${pos.left}px`,
              width: '280px',
              zIndex: 9999,
              pointerEvents: 'none',
            }}
            className="tooltip-popover p-3 text-left text-xs"
          >
            <div className="mb-1 flex items-center gap-1.5 font-semibold" style={{ color: 'var(--text-primary)' }}>
              <span
                className="inline-block h-1.5 w-1.5 rounded-full"
                style={{ backgroundColor: 'var(--accent)' }}
              />
              <span>{title}</span>
            </div>
            <p className="leading-relaxed" style={{ color: 'var(--text-secondary)' }}>
              {meaning}
            </p>
            {example && (
              <div
                className="mt-2 rounded-lg px-2 py-1.5 text-[11px] leading-snug"
                style={{
                  backgroundColor: 'var(--accent-soft)',
                  border: '1px solid var(--accent-border)',
                  color: 'var(--accent-text)',
                }}
              >
                <span className="font-semibold">Example: </span>
                {example}
              </div>
            )}
          </div>,
          document.body
        )}
    </span>
  );
}

export const TOOLTIP_CONTENT = {
  avgAiTat: {
    title: 'Avg AI TAT',
    meaning: 'Average time the AI pipeline takes from claim upload to completed adjudication.',
    example: 'If 10 claims take 4.2s each on average, Avg AI TAT is 4.2s.',
  },
  p95AiTat: {
    title: 'P95 AI TAT',
    meaning: '95% of claims finish AI adjudication faster than this time — catches slow outliers.',
    example: 'P95 of 12.0s means 19 out of 20 claims finish in under 12s.',
  },
  avgReviewTat: {
    title: 'Avg Review TAT',
    meaning: 'Average time from AI completion until an officer records a final decision.',
    example: 'Measures queue wait + officer review speed.',
  },
  stpRate: {
    title: 'STP Rate (%)',
    meaning: 'Straight-Through Processing: % of ready claims approved/settled with no officer override or manual query.',
    example: '70% STP means 7 of 10 claims needed zero manual changes.',
  },
  overrideRate: {
    title: 'Override Rate (%)',
    meaning: '% of reviewed claims where an officer changed the AI decision or payable amount.',
    example: 'Lower is better; high override rates signal a policy rule or OCR gap.',
  },
  avgCost: {
    title: 'Avg ₹/Claim',
    meaning: 'Average LLM API token cost per processed claim in Indian Rupees.',
    example: '₹0.45/claim means 1,000 claims cost ~₹450 in AI inference.',
  },
  decisionAccuracy: {
    title: 'Decision Accuracy',
    meaning: 'Share of eval claims where AI predicted the exact same decision (approve/partial/reject/query) as gold truth.',
    example: '0.90 (or 90%) means 18 of 20 claims matched the expected decision.',
  },
  exactMatch: {
    title: 'Exact Match %',
    meaning: '% of eval claims where both the decision and the exact payable rupee amount match gold truth.',
    example: 'Even a ₹10 difference fails exact match.',
  },
  payableMae: {
    title: 'Payable MAE (₹)',
    meaning: 'Mean Absolute Error: average rupee gap between AI payable amount and gold-truth payable amount.',
    example: 'MAE of ₹250 means predictions are off by ₹250 on average.',
  },
  fieldF1: {
    title: 'Field F1',
    meaning: 'Harmonic mean of precision and recall across extracted document fields (dates, diagnosis, totals).',
    example: '0.95 means very few missed or hallucinated fields.',
  },
  evalCost: {
    title: 'Cost per Claim (₹)',
    meaning: 'Average AI inference cost incurred per claim during this evaluation run.',
    example: 'Compare across models to track accuracy per rupee spent.',
  },
  latencyPerStep: {
    title: 'Latency per Step',
    meaning: 'Average time spent in each pipeline stage (OCR, extraction, rule engine, fraud checks).',
    example: 'Helps spot bottlenecks like slow PDF rendering or vision OCR.',
  },
  daycare: {
    title: 'Day-care (24h Waiver)',
    meaning: 'Same-day procedures eligible under the 24-hour hospitalization waiver with no Clause 4.2 room-rent cap.',
    example: 'Cataract surgery discharged in 6 hours is routed as Day-care (v2).',
  },
  nonNetwork: {
    title: 'Non-Network Hospital',
    meaning: 'Adds a 15% co-pay stacked with any age co-pay, capped at 30% maximum total co-pay.',
    example: 'Senior 20% + Non-Network 15% = 30% (capped) on ₹50,000 → ₹35,000 payable.',
  },
  clause42: {
    title: 'Clause 4.2 — Room Rent Cap',
    meaning: 'Limits eligible room rent per day and applies proportionate deduction to linked hospital charges when exceeded.',
    example: 'If cap is ₹5k/day and room is ₹10k/day, linked surgery/doctor fees are reduced by 50%.',
  },
  clause51: {
    title: 'Clause 5.1 — Consumables',
    meaning: 'Non-payable administrative and disposable items (gloves, masks, kits, gowns) excluded from payout.',
    example: '₹1,200 billed for PPE kit & registration fee is fully deducted under Clause 5.1.',
  },
  query: {
    title: 'Query Decision',
    meaning: 'Claim cannot be safely auto-settled and needs officer/supervisor verification (missing info, unknown network, or mismatch).',
    example: 'An invoice with unknown hospital network status is flagged as Query until confirmed.',
  },
  ruleVersion: {
    title: 'Rule Version (v1 vs v2)',
    meaning: 'Admission-date routing: pre-2027 claims run on v1 policy rules; 2027+ claims route to v2 rules.',
    example: 'Dec 2026 admission → v1; Jan 2027 admission → v2 (updated day-care/co-pay rules).',
  },
};
