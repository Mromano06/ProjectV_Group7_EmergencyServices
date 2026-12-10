/**
 * @file Notifs.test.tsx
 * @brief Tests dashboard calls, unit dispatch, API interactions, and role-based controls.
 */


import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import App from '../App';
import { ApiError } from '../api/apiClient';
import { AuthProvider } from '../auth/AuthContext';
import { DispatchProvider } from '../state/DispatchContext';
import type { Role } from '../types/models';

// The console talks to the API only through emergencyApi, so the tests replace those calls
// with fakes (vi.fn) and keep the real converters. No server needed.
const api = vi.hoisted(() => ({
  listUnits: vi.fn(),
  listStations: vi.fn(),
  listHospitals: vi.fn(),
  listOpenIncidents: vi.fn(),
  createIncident: vi.fn(),
  assignUnits: vi.fn(),
  changeStatus: vi.fn(),
  fileReport: vi.fn(),
  releaseAssignment: vi.fn(),
  activeWarnings: vi.fn(),
  simulateWarning: vi.fn(),
  getBudget: vi.fn(),
  staffSummary: vi.fn(),
  submitExpense: vi.fn(),
  requestFunding: vi.fn(),
}));

vi.mock('../api/emergencyApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/emergencyApi')>()),
  emergencyApi: api,
}));

// Units arrive almost immediately, so a full call can finish inside one test.
const travel = vi.hoisted(() => ({ ms: 40_000 }));
vi.mock('../utils/DispatchMath', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../utils/DispatchMath')>()),
  estimateTravelMs: () => travel.ms,
}));

const STATION = { id: 'st-1', name: 'Station 1', type: 'Fire', latitude: 43.36, longitude: -80.31, address: null, units: [] };
const ENGINE = { id: 'u-engine', callSign: 'Engine 1', type: 'Engine', stationId: 'st-1', status: 'Available' };
const MEDIC = { id: 'u-medic', callSign: 'Medic 2', type: 'Ambulance', stationId: 'st-1', status: 'Available' };

function incident(id: string, description: string, type = 'Fire', severity = 1, status = 'Reported') {
  return {
    id, type, severity, status, latitude: 43.36, longitude: -80.31,
    reportedAt: new Date().toISOString(), address: `${id} King St`, description,
  };
}

const paged = <T,>(items: T[]) => ({ items, page: 1, pageSize: 100, totalCount: items.length });

let incidents: ReturnType<typeof incident>[];

beforeEach(() => {
  api.staffSummary.mockResolvedValue([
    { profession: 'Firefighter', count: 2, onDuty: 1 },
    { profession: 'Paramedic', count: 9, onDuty: 3 },
  ]);
  travel.ms = 40_000;
  incidents = [incident('inc-1', 'Structure fire'), incident('inc-2', 'Cardiac arrest', 'Medical', 2)];
  api.listUnits.mockImplementation(async () => paged([ENGINE, MEDIC]));
  api.listStations.mockResolvedValue([STATION]);
  api.listHospitals.mockResolvedValue([
    { id: 'h-1', name: 'General Hospital', location: { latitude: 43.38, longitude: -80.31, address: 'x' },
      erStatus: 'Open', availableBeds: 9, updatedAt: new Date().toISOString(), distanceKm: null },
  ]);
  api.listOpenIncidents.mockImplementation(async () => paged(incidents));
  api.createIncident.mockImplementation(async () => {
    incidents = [...incidents, incident('inc-3', 'Cat stuck in tree', 'Rescue', 4)];
    return { id: 'inc-3' };
  });
  api.assignUnits.mockResolvedValue([{ id: 'asg-1', incidentId: 'inc-1', unitId: 'u-engine', assignedAt: '', arrivedAt: null, releasedAt: null }]);
  api.changeStatus.mockResolvedValue({});
  api.fileReport.mockResolvedValue({});
  api.releaseAssignment.mockResolvedValue({});
  api.activeWarnings.mockResolvedValue([]);
  api.simulateWarning.mockResolvedValue({});
  api.getBudget.mockResolvedValue({
    departmentCode: 'EMS', departmentName: 'Emergency Services',
    allocated: 4500000, spent: 0, remaining: 4500000, currency: 'CAD',
  });
});

function showApp(role: Role = 'Dispatcher') {
  render(
    <AuthProvider initialRole={role}>
      <DispatchProvider>
        <App />
      </DispatchProvider>
    </AuthProvider>,
  );
}

const callsLoaded = (n: number) => screen.findByText(new RegExp(`Notifications \\(${n}\\)`));

async function sendEngineToFirstCall() {
  const user = userEvent.setup();
  await callsLoaded(2);
  await user.click(screen.getAllByRole('button', { name: /set as destination/i })[0]);
  await user.click(screen.getByRole('button', { name: /Engine 1/ }));
  await user.click(screen.getByRole('button', { name: 'Send Engine 1' }));
}

describe('Dispatch console (talking to the API)', () => {
  it('shows the open incidents from the API', async () => {
    showApp();
    expect(await callsLoaded(2)).toBeInTheDocument();
    const panel = screen.getByRole('region', { name: 'Notifications' });
    expect(within(panel).getByText('Structure fire')).toBeInTheDocument();
    expect(within(panel).getByText(/inc-1 King St/)).toBeInTheDocument();
    // New calls are also logged
    expect(screen.getByText('New call: Structure fire at inc-1 King St')).toBeInTheDocument();
  });

  it('shows "No unit sent" on every new call', async () => {
    showApp();
    await callsLoaded(2);
    expect(screen.getAllByText('No unit sent')).toHaveLength(2);
  });

  it('shows live staff counts from HR above the units (ES-FR-026)', async () => {
    showApp();
    expect(await screen.findByText('HR staff: 2 Firefighters · 9 Paramedics · 4 on duty')).toBeInTheDocument();
  });

  it('says so when HR staff counts cannot be read', async () => {
    api.staffSummary.mockRejectedValue(new ApiError(502, 'hr_unavailable', 'HR down'));
    showApp();
    expect(await screen.findByText('HR staff counts unavailable')).toBeInTheDocument();
  });

  it('lists available units with their station name', async () => {
    showApp();
    expect(await screen.findByText('Available units (2)')).toBeInTheDocument();
    expect(screen.getAllByText(/Station 1/).length).toBeGreaterThan(0);
  });

  it('+ Test call creates a real incident through the API', async () => {
    const user = userEvent.setup();
    showApp();
    await callsLoaded(2);

    await user.click(screen.getByRole('button', { name: '+ Test call' }));

    expect(api.createIncident).toHaveBeenCalledTimes(1);
    const body = api.createIncident.mock.calls[0][0];
    expect(body.location.latitude).toBeTypeOf('number');
    expect(await callsLoaded(3)).toBeInTheDocument();
  });

  it('lets a Dispatcher set a destination', async () => {
    const user = userEvent.setup();
    showApp();
    await callsLoaded(2);

    await user.click(screen.getAllByRole('button', { name: /set as destination/i })[0]);

    expect(screen.getByRole('button', { name: /destination set/i })).toBeInTheDocument();
  });

  it('hides dispatch controls from a Viewer', async () => {
    showApp('Viewer');
    await callsLoaded(2);

    expect(screen.queryByRole('button', { name: /set as destination/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: '+ Test call' })).not.toBeInTheDocument();
  });

  it('sending a unit assigns it in the API and moves the call to En Route', async () => {
    showApp();
    await sendEngineToFirstCall();

    await waitFor(() => expect(api.assignUnits).toHaveBeenCalledWith('inc-1', ['u-engine']));
    expect(api.changeStatus).toHaveBeenCalledWith('inc-1', 'EnRoute');
    expect(await screen.findByText('Units out (1)')).toBeInTheDocument();
  });

  it('shows the API error and sends nothing when the assignment is refused', async () => {
    api.assignUnits.mockRejectedValue(new ApiError(409, 'unit_unavailable', 'Unit is unavailable.'));
    showApp();
    await sendEngineToFirstCall();

    expect(await screen.findByText(/Could not send Engine 1/)).toBeInTheDocument();
    expect(screen.getByText('Unit is unavailable.')).toBeInTheDocument();
    expect(screen.getByText('Units out (0)')).toBeInTheDocument();
  });

  it('when the right unit arrives, the incident is closed with an after-action report', async () => {
    travel.ms = 0; // arrives on the next clock tick
    showApp('Admin');
    await sendEngineToFirstCall();

    await waitFor(() => expect(api.fileReport).toHaveBeenCalled(), { timeout: 4000 });
    expect(api.changeStatus).toHaveBeenCalledWith('inc-1', 'OnScene');
    expect(api.changeStatus).toHaveBeenCalledWith('inc-1', 'Resolved');
    const [id, report] = api.fileReport.mock.calls[0];
    expect(id).toBe('inc-1');
    expect(report.outcome).toMatch(/Successful|Unsuccessful/);
    expect(report.deaths).toBeGreaterThanOrEqual(0);
  });

  it('recalling a unit releases its assignment in the API', async () => {
    const user = userEvent.setup();
    showApp();
    await sendEngineToFirstCall();
    const tracker = await screen.findByRole('region', { name: 'Units en route' });

    await user.click(within(tracker).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(api.releaseAssignment).toHaveBeenCalledWith('inc-1', 'asg-1'));
  });

  it('shows Offline and logs it once when the API cannot be reached', async () => {
    api.listOpenIncidents.mockRejectedValue(new ApiError(0, 'network_error', 'Cannot reach the Emergency API.'));
    showApp();

    expect(await screen.findByText(/Offline – retrying/)).toBeInTheDocument();
    expect(screen.getAllByText('Lost connection to the Emergency API')).toHaveLength(1);
  });

  it('shows active weather warnings from the API', async () => {
    api.activeWarnings.mockResolvedValue([{
      id: 'w-1', type: 'Freezing Rain', severity: 'Warning', area: 'Downtown', description: null,
      startsAt: new Date().toISOString(), endsAt: new Date(Date.now() + 3600_000).toISOString(),
      status: 'Active', source: 'Simulated', affectsTransit: true,
    }]);
    showApp();

    const bar = await screen.findByRole('region', { name: 'Active weather warnings' });
    expect(await within(bar).findByText('Freezing Rain')).toBeInTheDocument();
    expect(within(bar).getByText(/affects transit/)).toBeInTheDocument();
  });

  it('shows the most serious warning first, with an end time that names the day', async () => {
    const soon = new Date(Date.now() + 3600_000).toISOString();
    const tomorrow = new Date(Date.now() + 26 * 3600_000).toISOString();
    api.activeWarnings.mockResolvedValue([
      { id: 'w-a', type: 'Fog', severity: 'Advisory', area: 'North end', description: null,
        startsAt: soon, endsAt: soon, status: 'Active', source: 'Simulated', affectsTransit: false },
      { id: 'w-w', type: 'Blizzard', severity: 'Warning', area: 'City-wide', description: null,
        startsAt: soon, endsAt: tomorrow, status: 'Active', source: 'Simulated', affectsTransit: true },
    ]);
    showApp();

    const bar = await screen.findByRole('region', { name: 'Active weather warnings' });
    const chips = await within(bar).findAllByRole('listitem');
    expect(chips[0]).toHaveTextContent('Blizzard');
    expect(chips[0]).toHaveClass('wx-Warning');
    expect(chips[1]).toHaveTextContent('Fog');
    expect(chips[0]).toHaveTextContent(/until (tomorrow|\w{3}, \w{3} \d+,)/); // never just a bare time
  });

  it('says when there are no active warnings, and shows the signed-in user', async () => {
    showApp('Dispatcher');

    expect(await screen.findByText('No active weather warnings')).toBeInTheDocument();
    expect(screen.getByText(/\(Dispatcher\)/)).toBeInTheDocument();
  });
});