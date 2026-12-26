#!/usr/bin/env python3
"""Generate clean, minimal valid PDF 1.4 claim packets (bill.pdf + discharge_summary.pdf)
for the 6 M7 evaluation cases using only the Python standard library.
"""

from pathlib import Path

BASE_DIR = Path(__file__).resolve().parent / "m7_pdfs"

CASES = [
    {
        "claim_id": "M7_001",
        "policy_number": "STH2401961",
        "patient_name": "Prakash Bhatt",
        "patient_age": 46,
        "plan": "SMART",
        "sum_insured": "INR 3,00,000",
        "hospital": "Lotus Eye Centre",
        "network": True,
        "admission_date": "2027-01-05",
        "discharge_date": "2027-01-05",
        "diagnosis": "Cataract (H25.9)",
        "bill_number": "LEC-2027-0105",
        "room_category": "Day-care Bed",
        "discharge_note": "Admitted and discharged on the same day (2027-01-05). Uncomplicated phacoemulsification cataract surgery performed under topical anaesthesia as a day-care procedure.",
        "items": [
            ("Day-care Bed", "room_rent", 6000),
            ("Phaco Cataract Surgery", "surgeon", 42000),
            ("Surgical Gloves", "non_payable", 2000),
        ],
    },
    {
        "claim_id": "M7_002",
        "policy_number": "STH2400074",
        "patient_name": "Geeta Menon",
        "patient_age": 52,
        "plan": "SMART",
        "sum_insured": "INR 5,00,000",
        "hospital": "Apollo Lite Clinic",
        "network": True,
        "admission_date": "2027-01-10",
        "discharge_date": "2027-01-11",
        "diagnosis": "Chemotherapy - Day-care infusion",
        "bill_number": "ALC-2027-0110",
        "room_category": "Day-care Recovery Room",
        "discharge_note": "Day-care chemotherapy session with overnight observation. Patient tolerated infusion well and was discharged stably on 2027-01-11.",
        "items": [
            ("Day-care Recovery Room", "room_rent", 8000),
            ("Chemotherapy Infusion", "pharmacy", 22000),
        ],
    },
    {
        "claim_id": "M7_003",
        "policy_number": "STH2402405",
        "patient_name": "Venkat Pillai",
        "patient_age": 50,
        "plan": "SMART",
        "sum_insured": "INR 10,00,000",
        "hospital": "Metro Heart Institute",
        "network": False,
        "admission_date": "2027-01-12",
        "discharge_date": "2027-01-15",
        "diagnosis": "Acute appendicitis (K35.8)",
        "bill_number": "MHI-2027-0112",
        "room_category": "Standard Room",
        "discharge_note": "Inpatient admission from 2027-01-12 to 2027-01-15 (3 days). Laparoscopic appendectomy completed without complication. Stable at discharge.",
        "items": [
            ("Room rent (3 days @ INR 5,000/day)", "room_rent", 15000),
            ("Surgery & Medicines", "surgeon", 45000),
        ],
    },
    {
        "claim_id": "M7_004",
        "policy_number": "STH2400962",
        "patient_name": "Geeta Saxena",
        "patient_age": 71,
        "plan": "SENIOR",
        "sum_insured": "INR 10,00,000",
        "hospital": "Apex Care Hospital",
        "network": False,
        "admission_date": "2027-01-15",
        "discharge_date": "2027-01-18",
        "diagnosis": "Pneumonia (J18.9)",
        "bill_number": "ACH-2027-0115",
        "room_category": "Standard Room",
        "discharge_note": "Inpatient admission from 2027-01-15 to 2027-01-18 (3 days). Treated with IV antibiotics and supportive care for community-acquired pneumonia. Recovered well.",
        "items": [
            ("Room rent (3 days @ INR 4,000/day)", "room_rent", 12000),
            ("Treatment & Labs", "diagnostic", 38000),
            ("Surgical Gloves", "non_payable", 2000),
        ],
    },
    {
        "claim_id": "M7_005",
        "policy_number": "STH2400814",
        "patient_name": "Lalitha Joshi",
        "patient_age": 68,
        "plan": "SENIOR",
        "sum_insured": "INR 10,00,000",
        "hospital": "Vijaya Renal Centre",
        "network": False,
        "admission_date": "2027-01-18",
        "discharge_date": "2027-01-18",
        "diagnosis": "Lithotripsy (kidney stones)",
        "bill_number": "VRC-2027-0118",
        "room_category": "Day-care Bed",
        "discharge_note": "Day-care lithotripsy performed on 2027-01-18 with same-day discharge. No overnight hospitalisation required.",
        "items": [
            ("Day-care Bed", "room_rent", 12000),
            ("Lithotripsy Procedure", "surgeon", 28000),
        ],
    },
    {
        "claim_id": "M7_006",
        "policy_number": "STH2400222",
        "patient_name": "Lalitha Bhatt",
        "patient_age": 38,
        "plan": "FAMILY",
        "sum_insured": "INR 10,00,000",
        "hospital": "Metro Heart Institute",
        "network": False,
        "admission_date": "2026-12-31",
        "discharge_date": "2026-12-31",
        "diagnosis": "Dialysis",
        "bill_number": "MHI-2026-1231",
        "room_category": "Standard Room",
        "discharge_note": "Admitted on 2026-12-31 and discharged on 2026-12-31 following routine hemodialysis session. Cut-off test claim prior to 2027-01-01 policy year.",
        "items": [
            ("Room rent (1 day)", "room_rent", 5000),
            ("Dialysis Procedure", "surgeon", 25000),
        ],
    },
]


def _escape_pdf_text(s: str) -> str:
    return (
        s.replace("\\", "\\\\")
        .replace("(", "\\(")
        .replace(")", "\\)")
        .encode("latin-1", "replace")
        .decode("latin-1")
    )


def _wrap_text(text: str, max_chars: int = 80) -> list[str]:
    words = text.split()
    lines: list[str] = []
    cur = ""
    for w in words:
        candidate = f"{cur} {w}".strip()
        if len(candidate) <= max_chars:
            cur = candidate
        else:
            if cur:
                lines.append(cur)
            cur = w
    if cur:
        lines.append(cur)
    return lines


def write_simple_pdf(output_path: Path, title: str, lines: list[str]) -> None:
    """Write a minimal valid PDF 1.4 document with Helvetica text."""
    content_ops = ["BT", "/F1 14 Tf", "50 760 Td", f"({_escape_pdf_text(title)}) Tj", "/F1 10 Tf", "0 -24 Td"]
    for line in lines:
        content_ops.append(f"({_escape_pdf_text(line)}) Tj")
        content_ops.append("0 -15 Td")
    content_ops.append("ET")
    stream_bytes = "\n".join(content_ops).encode("latin-1", "replace")

    objs: list[bytes] = [
        b"1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
        b"2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
        b"3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>\nendobj\n",
        b"4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n",
        f"5 0 obj\n<< /Length {len(stream_bytes)} >>\nstream\n".encode("ascii") + stream_bytes + b"\nendstream\nendobj\n",
    ]

    buf = bytearray(b"%PDF-1.4\n%\xe2\xe3\xcf\xd3\n")
    offsets = [0]
    for obj in objs:
        offsets.append(len(buf))
        buf.extend(obj)

    xref_pos = len(buf)
    buf.extend(f"xref\n0 {len(objs) + 1}\n".encode("ascii"))
    buf.extend(b"0000000000 65535 f \n")
    for off in offsets[1:]:
        buf.extend(f"{off:010d} 00000 n \n".encode("ascii"))

    buf.extend(
        f"trailer\n<< /Size {len(objs) + 1} /Root 1 0 R >>\nstartxref\n{xref_pos}\n%%EOF\n".encode("ascii")
    )

    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_bytes(bytes(buf))


def main() -> None:
    for c in CASES:
        claim_dir = BASE_DIR / c["claim_id"]
        total = sum(amt for _, _, amt in c["items"])

        bill_lines = [
            f"Hospital: {c['hospital']}",
            f"Bill Number: {c['bill_number']}",
            f"Claim ID: {c['claim_id']}",
            f"Policy Number: {c['policy_number']} ({c['plan']}, {c['sum_insured']})",
            f"Patient Name: {c['patient_name']}   Age: {c['patient_age']}",
            f"Admission Date: {c['admission_date']}   Discharge Date: {c['discharge_date']}",
            f"Room Category: {c['room_category']}",
            f"Diagnosis: {c['diagnosis']}",
            "-" * 72,
            "ITEMIZED CHARGES",
            "-" * 72,
        ]
        for desc, cat, amt in c["items"]:
            bill_lines.append(f"{desc} [{cat}] : INR {amt:,}")
        bill_lines.extend([
            "-" * 72,
            f"PRINTED GRAND TOTAL: INR {total:,}",
        ])

        discharge_lines = [
            f"Hospital: {c['hospital']}",
            f"Claim ID: {c['claim_id']}   Policy Number: {c['policy_number']}",
            f"Patient Name: {c['patient_name']}   Age: {c['patient_age']}",
            f"Admission Date: {c['admission_date']}",
            f"Discharge Date: {c['discharge_date']}",
            f"Room Category: {c['room_category']}",
            f"Primary Diagnosis: {c['diagnosis']}",
            "-" * 72,
            "CLINICAL SUMMARY / DISCHARGE NOTE",
            "-" * 72,
            *_wrap_text(c["discharge_note"], max_chars=78),
            "",
            "Status at Discharge: Stable",
        ]

        write_simple_pdf(claim_dir / "bill.pdf", f"FINAL HOSPITAL BILL - {c['hospital']}", bill_lines)
        write_simple_pdf(claim_dir / "discharge_summary.pdf", f"DISCHARGE SUMMARY - {c['hospital']}", discharge_lines)

    print(f"Generated {len(CASES) * 2} PDFs in {BASE_DIR}")


if __name__ == "__main__":
    main()
