'use client';

/**
 * CHG-251: small parts the Backfill tab's steps share (the ? hint, counts as "95,612", a count with its noun, the row of buttons
 * under a step). `plural` is shared with the Pipeline Health gap rows.
 */
import React from 'react';
import { Toggletip } from '../../../ui/Toggletip';

export const help = (label: string, text: string) => <Toggletip variant="how-to" label={label}><p>{text}</p></Toggletip>;

/** A count as the app writes it: "95,612". */
export const count = (n: number): string => n.toLocaleString('en-GB');

/** A count with its noun in the right number (review M-3): plural(1, 'sample', 'samples') is "1 sample", 95612 gives "95,612 samples". */
export const plural = (n: number, one: string, many: string): string => `${count(n)} ${n === 1 ? one : many}`;

/** The buttons under a step: `start` on the left (Cancel, ← Back), the step's action on the right (as in Add data source). */
export const StepFoot: React.FC<{ start?: React.ReactNode; children: React.ReactNode }> = ({ start, children }) => (
  <div className="cpm-admin-steps__foot">
    {start}
    <span className="cpm-admin-steps__grow" />
    {children}
  </div>
);
