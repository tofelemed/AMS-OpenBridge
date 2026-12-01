// CHG-195 (owner review item 19): two small additions to the standard table, for System Response. `rowClassName` marks a
// row (a censored event, a quantity that does not apply, drawn muted); `groupOf` puts a group heading row above the first row
// of each group (the models table's Candidate / Other groups). Rows arrive already in group order.
import React from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { DataTable, type Column } from './DataTable';

afterEach(cleanup);

interface Row { id: string; group: string; muted?: boolean }
const ROWS: Row[] = [{ id: 'a', group: 'Candidate (2)' }, { id: 'b', group: 'Candidate (2)', muted: true }, { id: 'c', group: 'Other (1)' }];
const COLUMNS: Array<Column<Row>> = [{ key: 'id', header: 'Id', cell: r => r.id }, { key: 'g', header: 'Group', cell: r => r.group }];

describe('DataTable row classes and groups', () => {
  it('gives a row the class the page asks for', () => {
    render(<DataTable caption="Rows" columns={COLUMNS} rows={ROWS} rowKey={r => r.id} rowClassName={r => (r.muted ? 'cpm-row--muted' : undefined)} />);
    const body = [...document.querySelectorAll('tbody tr')];
    expect(body.map(tr => tr.className)).toEqual(['', 'cpm-row--muted', '']);
  });

  it('puts one heading row above each group, spanning the columns, never focusable or selectable', () => {
    const onSelect = vi.fn();
    render(<DataTable caption="Rows" columns={COLUMNS} rows={ROWS} rowKey={r => r.id} groupOf={r => r.group} onSelect={onSelect} />);
    const heads = [...document.querySelectorAll('tbody tr.ui-table__group-row')];
    expect(heads.map(tr => tr.textContent)).toEqual(['Candidate (2)', 'Other (1)']);
    const cell = heads[0].querySelector('th')!;
    expect(cell.getAttribute('colspan')).toBe('2');
    expect(cell.getAttribute('scope')).toBe('colgroup');
    expect(heads[0].hasAttribute('tabindex')).toBe(false);
    fireEvent.click(heads[0]);
    expect(onSelect).not.toHaveBeenCalled();
    expect([...document.querySelectorAll('tbody tr')].map(tr => tr.textContent)).toEqual(['Candidate (2)', 'aCandidate (2)', 'bCandidate (2)', 'Other (1)', 'cOther (1)']);
    fireEvent.click(screen.getByText('c'));
    expect(onSelect).toHaveBeenCalledWith(ROWS[2]);
  });

  // CHG-251: a row's own message line (the gap list's refusal or failed run) sits under it, across every column
  it('puts a row detail line under its row, spanning the columns, only where the page gives one', () => {
    render(<DataTable caption="Rows" columns={COLUMNS} rows={ROWS} rowKey={r => r.id} rowDetail={r => (r.muted ? <span>Failed: x</span> : null)} />);
    const body = [...document.querySelectorAll('tbody tr')];
    expect(body.map(tr => tr.className)).toEqual(['', 'ui-table__has-detail', 'ui-table__detail', '']);
    expect(body[2].textContent).toBe('Failed: x');
    expect(body[2].querySelector('td')?.getAttribute('colspan')).toBe('2');
    expect(body[2].hasAttribute('tabindex')).toBe(false);
  });

  it('names each cell after its column (data-label), so a page can stack its rows at a narrow width (CHG-201)', () => {
    const cols: Array<Column<Row>> = [...COLUMNS, { key: 'x', header: <span>?</span>, label: 'Help', cell: () => 'x' }, { key: 'y', header: '', cell: () => '›' }];
    render(<DataTable caption="Rows" columns={cols} rows={ROWS.slice(0, 1)} rowKey={r => r.id} />);
    const cells = [...document.querySelectorAll('tbody td')];
    expect(cells.map(td => td.getAttribute('data-label'))).toEqual(['Id', 'Group', 'Help', null]);
  });
});
