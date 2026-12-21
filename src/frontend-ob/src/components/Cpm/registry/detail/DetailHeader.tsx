/**
 * CHG-201 (owner-approved mockup, 15 Nov 2026): the Loop detail page's head. "‹ All loops" back to the list it was opened from,
 * the eyebrow "Set up · Loop Registry", the tag as the title, the description under it (without the tag), the state pill
 * (Monitoring on / Monitoring off / Retired) and the readiness pill. The actions keep today's permissions (CHG-168 LoopActions):
 * Resend to analysis (the old "Re-project links & republish evidence", renamed, with its ?), Retire loop / Restore loop, and Edit
 * loop, the one primary, waiting for a restore on a retired loop. The receipt of the last action sits under them (CHG-098).
 * CHG-451 (owner review 21 Dec 2026): the tag and one line ("Flow controller · FCS0101", said once on the page) and one state
 * pill; the eyebrow, the readiness pill (on the Ready for analysis card) and the Resend ? went.
 */
import React from 'react';
import { Link } from 'react-router-dom';
import type { CpmLoop } from '../../../../api/cpmApi';
import { useRepublishEvidence } from '../../../../hooks/useCpm';
import { ActionReceipt, byNow, receiptDone, receiptFailed, useReceiptUser, type Receipt } from '../../ActionReceipt';
import ReasonedButton from '../../ReasonedButton';
import { describeLoop } from '../loopFacts';
import { WordPill, type PillWord } from '../WordPill';

const NEEDS_MANAGE = 'Needs the cpm.manage permission';
const RESTORE_FIRST = 'Restore the loop first';

const statePill = (loop: CpmLoop): PillWord => {
  if (!loop.isActive) return { label: 'Retired', tone: 'muted', glyph: '⊘' };
  return loop.monitoringEnabled ? { label: 'Monitoring on', tone: 'plain' } : { label: 'Monitoring off', tone: 'muted', glyph: '○' };
};

/** "‹ All loops", to the list at the address the page was opened from. */
export const BackToList: React.FC<{ href: string }> = ({ href }) => (
  <Link className="cpm-reg-back" to={href}><span aria-hidden>{'‹ '}</span>All loops</Link>
);

export const DetailHeader: React.FC<{
  loop: CpmLoop;
  listHref: string;
  canManage: boolean;
  receipt: Receipt | null;
  onReceipt: (r: Receipt) => void;
  onEdit: () => void;
  onRetire: (mode: 'retire' | 'restore') => void;
}> = ({ loop, listHref, canManage, receipt, onReceipt, onEdit, onRetire }) => {
  const republish = useRepublishEvidence();
  const user = useReceiptUser();
  const retired = !loop.isActive;
  const text = describeLoop(loop);
  const resend = () => republish.mutate(loop.loopId, {
    onSuccess: () => onReceipt(receiptDone(`Sent ${loop.loopId} to the analysis again ${byNow(user)}.`, loop.loopId)),
    onError: err => onReceipt(receiptFailed(`Sending ${loop.loopId} to the analysis`, err, loop.loopId)),
  });
  return (
    <div className="cpm-reg-detail-head">
      <BackToList href={listHref} />
      <header className="cpm-workspace-header">
        <div className="cpm-reg-detail-head__id">
          <h1 className="cpm-title">{loop.loopId}</h1>
          {text && <p className="cpm-reg-detail-head__lead">{text}</p>}
          <div className="cpm-reg-detail-head__pills">
            <WordPill word={statePill(loop)} />
          </div>
        </div>
        <div className="cpm-workspace-header__actions cpm-reg-detail-head__actions">
          <ReasonedButton variant="normal" disabled={!canManage || republish.isPending} reason={canManage ? null : NEEDS_MANAGE} onClick={resend}
            title={canManage ? 'Sends this loop’s settings to the analysis again, after a change.' : undefined}>
            {republish.isPending ? 'Sending…' : 'Resend to analysis'}
          </ReasonedButton>
          <ReasonedButton variant="normal" disabled={!canManage} reason={NEEDS_MANAGE} onClick={() => onRetire(retired ? 'restore' : 'retire')}>
            {retired ? 'Restore loop' : 'Retire loop'}
          </ReasonedButton>
          <ReasonedButton variant="raised" disabled={!canManage || retired} reason={canManage ? RESTORE_FIRST : NEEDS_MANAGE} onClick={onEdit}>
            Edit loop
          </ReasonedButton>
        </div>
      </header>
      <ActionReceipt receipt={receipt?.key === loop.loopId ? receipt : null} />
    </div>
  );
};

export default DetailHeader;
