/**
 * CHG-455 (owner, 31 Dec 2026): one short text in the page header that says when the figures were calculated. Only when they
 * are not current (more than 60 minutes old) or when there is none; nothing while all is well. A lost connection is
 * the strip's to say (ConnectivityBanner), a failed read its own error card's.
 */
import React from 'react';
import { fmtWhen } from './blocks/whenText';

export const LastCalculated: React.FC<{
  /** The window end of the figures; null = there is no result; undefined = not read (yet). */
  at: number | string | null | undefined;
  late: boolean;
}> = ({ at, late }) => {
  if (at === null) return <span className="cpm-lastcalc">No result available</span>;
  if (at === undefined || !late) return null;
  return <span className="cpm-lastcalc">Last calculated {fmtWhen(at)}</span>;
};

export default LastCalculated;
