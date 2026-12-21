// SME review #21 (CHG-057): an unavailable action says why (CHG-449: as hover text); empty states give a way forward.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { ReasonedButton } from './ReasonedButton';
import { EmptyState } from './shared';

vi.mock('@oicl/openbridge-webcomponents-react/components/button/button', () => ({
  ObcButton: (p: { children?: React.ReactNode; disabled?: boolean; title?: string; 'aria-describedby'?: string; onClick?: () => void }) =>
    React.createElement('button', { disabled: p.disabled, title: p.title, 'aria-describedby': p['aria-describedby'], onClick: p.onClick }, p.children),
}));
afterEach(cleanup);

describe('ReasonedButton', () => {
  // CHG-449 (owner review 21 Dec 2026): the reason is hover text, not a line under the button
  it('gives a disabled action its reason as hover text and as its description, with no visible line under it', () => {
    const { container } = render(<ReasonedButton disabled reason="Needs the cpm.manage permission">Acknowledge</ReasonedButton>);
    const button = screen.getByRole('button', { name: 'Acknowledge' });
    expect(button.getAttribute('title')).toBe('Needs the cpm.manage permission');
    expect((container.firstChild as HTMLElement).getAttribute('title')).toBe('Needs the cpm.manage permission');
    const why = screen.getByText('Needs the cpm.manage permission');
    expect(button.getAttribute('aria-describedby')).toBe(why.id);
    expect(why.className).toBe('ui-sr');
    expect(container.querySelector('.cpm-reasoned__why')).toBeNull();
  });
  it('puts the reason before an explicit title while disabled, and the title back once enabled', () => {
    const { rerender } = render(<ReasonedButton disabled reason="Nothing to save" title="Save the loop">Save</ReasonedButton>);
    expect(screen.getByRole('button', { name: 'Save' }).getAttribute('title')).toBe('Nothing to save');
    rerender(<ReasonedButton reason="Nothing to save" title="Save the loop">Save</ReasonedButton>);
    expect(screen.getByRole('button', { name: 'Save' }).getAttribute('title')).toBe('Save the loop');
  });
  it('says nothing while the action is available', () => {
    const { container } = render(<ReasonedButton reason="Needs the cpm.manage permission">Acknowledge</ReasonedButton>);
    expect(screen.queryByText('Needs the cpm.manage permission')).toBeNull();
    expect(screen.getByRole('button', { name: 'Acknowledge' }).getAttribute('title')).toBeNull();
    expect((container.firstChild as HTMLElement).getAttribute('title')).toBeNull();
  });
});

describe('EmptyState', () => {
  it('states what, why and where next', () => {
    render(<MemoryRouter><EmptyState title="No response events for this loop" copy="None qualified in the retained period."
      next={[{ label: 'Setpoint changes in Historical', to: '/cpm/historical?loop=FIC10401' }]} /></MemoryRouter>);
    expect(screen.getByRole('heading', { name: 'No response events for this loop' })).toBeTruthy();
    expect(screen.getByText('None qualified in the retained period.')).toBeTruthy();
    expect(screen.getByRole('link', { name: /Setpoint changes in Historical/ }).getAttribute('href')).toBe('/cpm/historical?loop=FIC10401');
  });
});
