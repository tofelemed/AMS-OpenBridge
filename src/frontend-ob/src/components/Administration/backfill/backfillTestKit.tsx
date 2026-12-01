// Fixtures and helpers shared by the Backfill tab tests (CHG-251). The module mocks live in each test file: vi.mock is hoisted
// per file. Every helper drives the page the way a user does: labels, roles and the texts on the buttons.
import { fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { BackfillTab } from './BackfillTab';
import { useAuthStore } from '../../../store/authStore';

export const NEXT = "Next: What's missing →";

/** A data source as the list returns it; a plant history source unless `over` says otherwise. */
export const source = (configId: string, name: string, over: Record<string, unknown> = {}) =>
  ({ configId, name, sourceType: 'IOTDB', isActive: true, ...over });

export const PREVIEW = {
  loops: [{ loopId: 'FIC101', firstOtUtc: 'a', lastOtUtc: 'b', hours: [{ hourUtc: '2026-11-01T00:00:00Z', expected: 720, onOt: 700, inOurs: 100, toLoad: 600 }] }],
  skipped: [{ loopId: 'XX', reason: 'Retired loop' }],
};

/** 58 loops over 19 hours: 95,612 slots missing and 2,661,840 samples on the plant history, one loop not loaded. */
export function bigPreview() {
  const hours = Array.from({ length: 19 }, (_, i) => new Date(Date.UTC(2026, 10, 29, 18 + i)).toISOString());
  const cells = 58 * hours.length;
  const share = (total: number, k: number) => Math.floor(total / cells) + (k < total % cells ? 1 : 0);
  const loops = Array.from({ length: 58 }, (_, l) => ({
    loopId: `LIC${String(l).padStart(5, '0')}`, firstOtUtc: null, lastOtUtc: null,
    hours: hours.map((hourUtc, h) => {
      const missing = share(95_612, l * hours.length + h);
      return { hourUtc, expected: 720, onOt: share(2_661_840, l * hours.length + h), inOurs: 720 - missing, toLoad: missing };
    }),
  }));
  return { loops, skipped: [{ loopId: 'PIC51208', reason: 'no data on the plant history' }] };
}

/** An axios-shaped refusal: axios.isAxiosError reads only the flag. */
export const httpError = (status: number, data?: object) =>
  Object.assign(new Error(`Request failed with status code ${status}`), { isAxiosError: true, response: { status, data } });

export const show = () => render(
  <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
    <BackfillTab />
  </QueryClientProvider>,
);
/** The page with its sources read: the Range step is on screen. */
export const open = async () => {
  show();
  await screen.findByRole('button', { name: NEXT });
};

export const button = (name: string) => screen.getByRole('button', { name }) as HTMLButtonElement;
export const tab = (name: string) => screen.getByRole('tab', { name }) as HTMLButtonElement;
export const allLoops = () => screen.getByRole('checkbox', { name: 'All loops' }) as HTMLInputElement;
export const loopsBox = () => screen.getByRole('textbox', { name: 'Loops' }) as HTMLTextAreaElement;
export const range = (from: string, to: string, zone = 'UTC') => {
  fireEvent.change(screen.getByLabelText(`From · ${zone}`), { target: { value: from } });
  fireEvent.change(screen.getByLabelText(`To · ${zone}`), { target: { value: to } });
};
export const typeLoops = (text: string) => fireEvent.change(loopsBox(), { target: { value: text } });
export const fill = () => {
  range('2026-11-01T00:00', '2026-11-02T00:00');
  typeLoops('FIC101, FIC101 TIC7');
};
export const next = () => fireEvent.click(button(NEXT));
/** Range filled and checked: the What's missing step with Start on screen. */
export const toMissing = async () => {
  fill();
  next();
  return (await screen.findByRole('button', { name: 'Start' })) as HTMLButtonElement;
};
export const signIn = (username: string) => useAuthStore.setState({
  user: { user_id: 'u', username, email: '', role: 'Admin', is_active: true, permissions: ['ingestion.manage'] }, status: 'authenticated', accessToken: 't',
});
export const signOut = () => useAuthStore.setState({ user: null, status: 'unauthenticated', accessToken: null });
