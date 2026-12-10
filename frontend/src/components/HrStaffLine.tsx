/**
 * @file HrStaffLine.tsx
 * @brief One line of live staffing from the Staff/HR service (ES-FR-026, SH-C11),
 *        e.g. "HR staff: 9 Paramedics · 2 Firefighters · 1 Dispatcher · 4 on duty".
 *
 * Read from our API's GET /staff/summary, which asks HR's GET /rosters/headcount each time.
 * Nothing is stored: HR owns staff records. Refreshed every minute.
 */

import { useEffect, useState } from 'react';
import { ApiError } from '../api/apiClient';
import { emergencyApi, type StaffCountDto } from '../api/emergencyApi';

export const HR_STAFF_POLL_MS = 60_000;

const plural = (count: number, word: string) => `${count} ${word}${count === 1 ? '' : 's'}`;

export default function HrStaffLine() {
  const [counts, setCounts] = useState<StaffCountDto[] | null>(null);
  const [state, setState] = useState<'ok' | 'failed' | 'hidden'>('ok');

  useEffect(() => {
    let cancelled = false;
    const load = () =>
      emergencyApi.staffSummary()
        .then((c) => { if (!cancelled) { setCounts(c ?? []); setState('ok'); } })
        // 403: this role may not read HR staffing, so show nothing rather than an error.
        .catch((e) => { if (!cancelled) setState(e instanceof ApiError && e.status === 403 ? 'hidden' : 'failed'); });
    void load();
    const timer = setInterval(() => void load(), HR_STAFF_POLL_MS);
    return () => { cancelled = true; clearInterval(timer); };
  }, []);

  if (state === 'hidden') return null;
  if (state === 'failed') return <p className="hr-staff hr-staff-muted">HR staff counts unavailable</p>;
  if (!counts || counts.length === 0) return null;

  const onDuty = counts.reduce((sum, c) => sum + c.onDuty, 0);
  return (
    <p className="hr-staff" aria-label="HR staffing">
      HR staff: {counts.map((c) => plural(c.count, c.profession)).join(' · ')} · {onDuty} on duty
    </p>
  );
}