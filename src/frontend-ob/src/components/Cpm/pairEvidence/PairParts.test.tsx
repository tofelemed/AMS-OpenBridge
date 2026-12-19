// @vitest-environment jsdom
// CHG-335 (loop types Phase 6B round 1): the shares bar of a window and the role words beside a check's mark.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

vi.mock('../../../hooks/useLoopRelations', () => ({
  useLoopMembership: () => ({ cascade: { kind: 'CASCADE', role: 'SLAVE', partners: [{ loopId: 'TIC1', role: 'MASTER' }] } }),
}));
import { CascadeShares, RoleCheckFor } from './PairParts';

afterEach(cleanup);

describe('CascadeShares', () => {
  it('draws one run per state, sized by its share, with the words under it', () => {
    render(<CascadeShares shares={{ CLOSED: 0.75, OPEN_SLAVE_MANUAL: 0.25 }} />);
    const bar = screen.getByRole('img');
    expect(bar.getAttribute('aria-label')).toBe('Cascade state in this window: Cascade closed 75 % · Slave in manual 25 %');
    const segs = bar.querySelectorAll<HTMLElement>('.lt6-band__seg');
    expect([segs[0].style.left, segs[0].style.width, segs[1].style.left, segs[1].style.width]).toEqual(['0%', '75%', '75%', '25%']);
    expect(segs[1].className).toContain('lt6-band__seg--warn');
    expect(screen.getByTestId('cascade-shares').textContent).toBe('Of the window: Cascade closed 75 % · Slave in manual 25 %');
  });
  it('draws nothing without shares', () => {
    const { container } = render(<CascadeShares shares={null} />);
    expect(container.textContent).toBe('');
  });
});

describe('RoleCheckFor', () => {
  const wrap = (node: React.ReactNode) => render(<QueryClientProvider client={new QueryClient()}>{node}</QueryClientProvider>);
  it('says "Not applicable for this role" for a slave’s set-point check, the reason in the tooltip', () => {
    wrap(<RoleCheckFor loopId="FIC2" gate="G2" status="NOT_APPLICABLE" />);
    const words = screen.getByText('Not applicable for this role');
    expect(words.getAttribute('title')).toMatch(/slave takes its set point/);
  });
  it('mounts nothing for a check that ran, or without a query client', () => {
    const { container } = wrap(<RoleCheckFor loopId="FIC2" gate="G2" status="PASS" />);
    expect(container.textContent).toBe('');
    cleanup();
    const bare = render(<RoleCheckFor loopId="FIC2" gate="G2" status="NOT_APPLICABLE" />);
    expect(bare.container.textContent).toBe('');
  });
});
