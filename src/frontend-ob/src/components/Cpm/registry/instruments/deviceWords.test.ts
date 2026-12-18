// CHG-315 / CHG-325..328: the Instruments tab's pure rules. No comm wins over the kept state; never reported = Not checked; the
// export's types in a word; the plant selector's area and unit matched by number; a unit by its plant-model name; each dropdown
// counted with the OTHER filters applied; an import row and a device-list change in plain words.
import { describe, expect, it } from 'vitest';
import type { InstrumentListItem, PlannedRow } from '../../../../api/cpm/instruments';
import {
  changeText, countBy, devicesCsv, deviceTypeWord, filterDevices, gapInScope, historyText, inScope, linkText, missingText,
  parseView, stateKey, unitWord,
} from './deviceWords';

const item = (tag: string, over: Partial<InstrumentListItem> = {}, dev: Partial<InstrumentListItem['device']> = {}): InstrumentListItem => ({
  device: { tagKey: tag, tagName: tag, deviceTypeCode: 'Flow Transmitter', manufacturerName: 'Yokogawa', modelNumber: 'EJA110E', unitId: 'U-1001', ...dev },
  inLastImport: true, health: null, links: [], ...over,
});

describe('stateKey', () => {
  it('reads Not checked when nothing is known, the state otherwise, and No comm over the kept state', () => {
    expect(stateKey(null)).toBe('NOT_CHECKED');
    expect(stateKey({ noComm: false })).toBe('NOT_CHECKED');
    expect(stateKey({ state: 'F', noComm: false })).toBe('F');
    expect(stateKey({ state: 'S', noComm: true })).toBe('NO_COMM');
    expect(stateKey({ state: null, noComm: true })).toBe('NO_COMM');
  });
});

describe('deviceTypeWord', () => {
  it('names the export types in a word, unknown when blank, and keeps any other type as written', () => {
    expect(deviceTypeWord('Flow Transmitter')).toBe('Flow');
    expect(deviceTypeWord('Valve Positioner')).toBe('Valve positioner');
    expect(deviceTypeWord('Pressure Transmitter')).toBe('Pressure');
    expect(deviceTypeWord('Temperature Transmitter')).toBe('Temperature');
    expect(deviceTypeWord('Safety Transmitter')).toBe('Safety transmitter');
    expect(deviceTypeWord(' ')).toBe('Unknown type');
    expect(deviceTypeWord('Analyser')).toBe('Analyser');
  });
});

describe('inScope', () => {
  it('matches the plant selector by number; the unit wins over the area; no scope = every device', () => {
    const d = { areaId: 'AREA-100', unitId: 'U-1001' };
    expect(inScope(d, { area: '', unit: '' })).toBe(true);
    expect(inScope(d, { area: '', unit: 'u1001_polymerization' })).toBe(true);
    expect(inScope(d, { area: '', unit: 'u1002' })).toBe(false);
    expect(inScope(d, { area: 'section_100', unit: '' })).toBe(true);
    expect(inScope(d, { area: 'section_100', unit: 'u6002' })).toBe(false);
    expect(inScope({ areaId: null, unitId: null }, { area: '', unit: 'u1001' })).toBe(false);
  });
});

describe('unitWord', () => {
  const units = [{ contextualPath: 'hdpe/section_100/u1001', name: '1001 · Polymerization Reactor 1' }];
  it('names the unit from the plant model, Unassigned when blank, the id as written when unknown', () => {
    expect(unitWord('U-1001', units)).toBe('1001 · Polymerization Reactor 1');
    expect(unitWord('', units)).toBe('Unassigned');
    expect(unitWord('unassigned', units)).toBe('Unassigned');
    expect(unitWord('U-9999', units)).toBe('U-9999');
    expect(unitWord('U-1001', undefined)).toBe('U-1001');
  });
});

describe('filterDevices and countBy', () => {
  const items = [
    item('FT1', { health: { state: 'F', noComm: false }, links: [{ linkId: 'a', loopId: 'FIC1', signalRole: 'PV', linkKind: 'PRIMARY' }] }),
    item('FT2', { health: { state: 'OK', noComm: false } }),
    item('PT3', { health: { state: 'F', noComm: false } }, { deviceTypeCode: 'Pressure Transmitter', modelNumber: '2088' }),
  ];
  const f = { q: '', state: 'F' as const, type: 'Flow', linked: '' as const };

  it('applies every filter, the search over tag, model and loop, and a tile set', () => {
    expect(filterDevices(items, f).map(i => i.device.tagKey)).toEqual(['FT1']);
    expect(filterDevices(items, { ...f, state: '', type: '', q: '2088' }).map(i => i.device.tagKey)).toEqual(['PT3']);
    expect(filterDevices(items, { ...f, state: '', type: '', q: 'fic1' }).map(i => i.device.tagKey)).toEqual(['FT1']);
    expect(filterDevices(items, { ...f, state: '', type: '', linked: 'no' }).map(i => i.device.tagKey)).toEqual(['FT2', 'PT3']);
    expect(filterDevices(items, { ...f, state: '', type: '', only: new Set(['FT2']) }).map(i => i.device.tagKey)).toEqual(['FT2']);
  });

  it('leaves out the one filter being counted', () => {
    const states = countBy(filterDevices(items, f, 'state'), i => stateKey(i.health));
    expect(Object.fromEntries(states)).toEqual({ F: 1, OK: 1 });
    const types = countBy(filterDevices(items, f, 'type'), i => deviceTypeWord(i.device.deviceTypeCode));
    expect(Object.fromEntries(types)).toEqual({ Flow: 1, Pressure: 1 });
  });
});

describe('changeText', () => {
  const row = (over: Partial<PlannedRow>): PlannedRow => ({ line: 12, outcome: 'UNCHANGED', changes: {}, warnings: [], ...over });
  it('says each outcome in plain words', () => {
    expect(changeText(row({ outcome: 'NEW', record: { tagKey: 'TT1', tagName: 'TT1', deviceTypeCode: 'Temperature Transmitter', manufacturerName: 'Rosemount', modelNumber: '3144P', unitId: '2002' } })))
      .toBe('Added: Temperature · Rosemount 3144P · 2002');
    expect(changeText(row({ outcome: 'CHANGED', changes: { model_number: { from: '3051', to: '2088' }, unit_id: { from: null, to: '1002' } } })))
      .toBe('Model 3051 → 2088; Unit empty → 1002');
    expect(changeText(row({ outcome: 'DECOMMISSIONED' }))).toBe('Decommissioned: kept, cannot be linked');
    expect(changeText(row({ outcome: 'REJECTED', line: 212, reason: 'the tag has characters that are not allowed' })))
      .toBe('Row 212: the tag has characters that are not allowed');
    expect(changeText(row({ outcome: 'UNCHANGED' }))).toBe('No change');
  });
});

describe('the tab helpers', () => {
  it('reads the view from the address, unknown values as the list', () => {
    expect(parseView('nodev')).toBe('nodev');
    expect(parseView('never')).toBe('never');
    expect(parseView('unknown')).toBe('unknown');
    expect(parseView('x')).toBe('list');
    expect(parseView(null)).toBe('list');
  });

  it('names the missing devices and scopes a gap by its unit', () => {
    expect(missingText(['PV', 'VALVE'])).toBe('PV device · Valve positioner');
    expect(gapInScope({ unit: 'U1001' }, { unit: 'u1001' })).toBe(true);
    expect(gapInScope({ unit: 'u1002' }, { unit: 'u1001' })).toBe(false);
    expect(gapInScope({ unit: null }, { unit: '' })).toBe(true);
  });

  it('writes a link as the list shows it', () => {
    expect(linkText({ loopId: 'FIC10405', signalRole: 'PV', linkKind: 'PRIMARY' })).toBe('FIC10405 · PV');
    expect(linkText({ loopId: 'FIC10405', signalRole: 'PV', linkKind: 'COMPENSATION' })).toBe('FIC10405 · PV · compensation');
  });

  it('says a device-list change in plain words, whatever the stored shape', () => {
    expect(historyText({ action: 'CHANGE', changes: '{"model_number":{"From":"3051","To":"2088"}}' })).toBe('model 3051 → 2088, from the device list file');
    expect(historyText({ action: 'CHANGE', changes: '{"unit_id":{"from":null,"to":"1002"}}' })).toBe('unit empty → 1002, from the device list file');
    expect(historyText({ action: 'ADD', changes: '{}' })).toBe('Added, from the device list file');
    expect(historyText({ action: 'DECOMMISSION', changes: '{}' })).toBe('Decommissioned, from the device list file');
    expect(historyText({ action: 'CHANGE', changes: 'not json' })).toBe('Changed, from the device list file');
  });

  it('exports the filtered devices in the list’s words', () => {
    const csv = devicesCsv([item('FT1', { health: { state: 'S', noComm: true }, links: [{ linkId: 'a', loopId: 'FIC1', signalRole: 'PV', linkKind: 'PRIMARY' }] })], undefined);
    const [head, line] = csv.split('\n');
    expect(head).toBe('tag,type,manufacturer,model,protocol,plant_unit,linked_to,state,state_since,lifecycle');
    expect(line).toBe('FT1,Flow,Yokogawa,EJA110E,,U-1001,FIC1 · PV,No comm,,');
  });
});
