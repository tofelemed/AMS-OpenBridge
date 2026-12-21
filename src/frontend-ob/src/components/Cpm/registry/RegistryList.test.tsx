// CHG-201 (owner-approved mockup, 15 Nov 2026): the Loop Registry list is one full-width table. Loop (the tag, the description
// under it without the tag, a Not monitored / Retired pill), Type, Plant unit (the asset model's name), Valve position (with a ?),
// Ready for analysis, and a ›. The whole row opens the loop's page, by click or Enter. CHG-200: a loop with no type reads
// "Unknown type". CHG-317 (loop types Phase 6A): a Structure column after Type ("Single loop", or the kind and role, a
// structure that waits for confirmation marked, the partner a link). CHG-450 (UI cleanup): Loop (tag only, the description on
// hover) · Type · Structure · Ready for analysis · ›; Plant unit, Valve position and the ? heads left.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { CpmLoop } from '../../../api/cpmApi';
import { RegistryList } from './RegistryList';
import type { Membership } from './structures/structureWords';

afterEach(cleanup);

const P = 'hdpe/section_600/u6002';
const tags = { PV: `${P}/l.pv`, SP: `${P}/l.sp`, OP: `${P}/l.op`, MODE: `${P}/l.mode` };
const loop = (loopId: string, over: Partial<CpmLoop> = {}): CpmLoop => ({
  loopId, assetId: null, displayName: `Flow controller ${loopId} (FCS0101)`, site: 'hdpe', area: 'section_600', unit: 'u6002',
  loopType: 'FIC', criticality: 'medium', isActive: true, monitoringEnabled: true, tags, observabilityFlags: [], links: [],
  stepTestApproved: false, thresholdProfileId: null, engineering: { pvMin: 0, pvMax: 10, pvUnit: 'kg/h', opMin: 0, opMax: 100 }, ...over,
} as CpmLoop);
const ready = loop('FIC10302', {
  displayName: 'Reactor feed flow', tags: { ...tags, VP: `${P}/l.vp` }, links: [{ toLoopId: 'X', relType: 'PEER', origin: 'x' }],
});

const show = (rows: CpmLoop[], onOpen = vi.fn(), structures?: Map<string, Membership[]>) => {
  render(<MemoryRouter><RegistryList rows={rows} hrefFor={id => `/cpm/registry/${id}`} onOpen={onOpen} structures={structures} /></MemoryRouter>);
  return onOpen;
};
const rowOf = (id: string) => screen.getByRole('link', { name: id }).closest('tr')!;
const cells = (id: string) => [...rowOf(id).querySelectorAll('td')].map(td => td.textContent);

describe('RegistryList', () => {
  it('has five columns and no ? in the heads', () => {
    show([loop('FIC10401')]);
    expect(screen.getAllByRole('columnheader').map(h => h.textContent)).toEqual(['Loop', 'Type', 'Structure', 'Ready for analysis', 'Open the loop']);
    expect(document.querySelector('thead button')).toBeNull();
  });

  it('reads each loop in words: the tag only (its description on hover), type and readiness', () => {
    show([loop('FIC10401'), ready]);
    expect(cells('FIC10401')).toEqual(['FIC10401', 'Flow', '—', '!2 items to set', '›']);
    expect(cells('FIC10302')).toEqual(['FIC10302', 'Flow', '—', '✓Ready', '›']);
    expect(screen.getByRole('link', { name: 'FIC10401' }).getAttribute('title')).toBe('Flow controller · FCS0101');
    expect(screen.getByRole('link', { name: 'FIC10302' }).getAttribute('title')).toBe('Reactor feed flow');
  });

  it('shows Ready in the neutral tone and the items to set in amber, never green', () => {
    show([loop('FIC10401'), ready]);
    expect(within(rowOf('FIC10302')).getByText('Ready').closest('.cpm-pill')!.className).toContain('cpm-pill--muted');
    expect(within(rowOf('FIC10401')).getByText('2 items to set').closest('.cpm-pill')!.className).toContain('cpm-pill--warn');
    expect(document.querySelector('.cpm-pill--good')).toBeNull();
  });

  it('puts a muted pill beside the tag only for Not monitored and Retired; a retired loop has no readiness', () => {
    show([loop('OFF', { monitoringEnabled: false }), loop('OLD', { isActive: false, monitoringEnabled: false })]);
    expect(within(rowOf('OFF')).getByText('Not monitored')).toBeTruthy();
    expect(within(rowOf('OLD')).getByText('Retired')).toBeTruthy();
    expect(cells('OFF')[3]).toBe('!3 items to set');
    expect(cells('OLD')[3]).toBe('—');
  });

  it('shows each loop’s structure: Single loop, or the kind and role with the partner, a waiting one marked', () => {
    const structures = new Map<string, Membership[]>([
      ['TIC10101', [{ structureId: 'c1', kind: 'CASCADE', role: 'MASTER', waiting: false, partners: ['FIC10102'] }]],
      ['FIC10403', [{ structureId: 'r1', kind: 'RATIO', role: 'RATIO_SLAVE', waiting: true, partners: ['FIC10401'] }]],
    ]);
    show([loop('TIC10101'), loop('FIC10403'), loop('LIC1')], vi.fn(), structures);
    expect(cells('LIC1')[2]).toBe('Single loop');
    expect(cells('TIC10101')[2]).toContain('Cascade · master');
    expect(within(rowOf('TIC10101')).getByRole('link', { name: 'FIC10102' }).getAttribute('href')).toBe('/cpm/registry/FIC10102');
    expect(cells('FIC10403')[2]).toContain('To confirm');
  });

  it('names a loop type in words, an unknown one "Unknown type"', () => {
    show([loop('PIC1', { loopType: 'PIC' }), loop('X1', { loopType: 'UNKNOWN' })]);
    expect(cells('PIC1')[1]).toBe('Pressure');
    expect(cells('X1')[1]).toBe('Unknown type');
  });

  it('opens the loop from anywhere on its row, by click or Enter; the tag is a link but not a second tab stop', () => {
    const onOpen = show([loop('FIC10401'), ready]);
    fireEvent.click(rowOf('FIC10302').querySelectorAll('td')[2]);
    expect(onOpen).toHaveBeenLastCalledWith('FIC10302');
    fireEvent.keyDown(rowOf('FIC10401'), { key: 'Enter' });
    expect(onOpen).toHaveBeenLastCalledWith('FIC10401');
    const link = screen.getByRole('link', { name: 'FIC10401' });
    expect(link.getAttribute('href')).toBe('/cpm/registry/FIC10401');
    expect(link.getAttribute('tabindex')).toBe('-1');
    expect(rowOf('FIC10401').getAttribute('tabindex')).toBe('0');
  });
});
