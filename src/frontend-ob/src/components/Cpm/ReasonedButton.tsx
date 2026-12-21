/**
 * SME review #21 (CHG-057): an action that is unavailable says why, and the reason is tied to it for screen readers.
 * CHG-449 (owner review 21 Dec 2026): the reason is the button's hover text, not a line under it; the hidden copy keeps it in
 * the button's accessible description (and reachable on touch through a screen reader). The wrapper carries the hover text
 * too, as a browser may not show a tooltip over a disabled control. Paging ("Next" at the last page) and in-progress states
 * do not need it.
 */
import React, { useId } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';

export const ReasonedButton: React.FC<{
  variant?: 'normal' | 'raised' | 'flat';
  disabled?: boolean;
  /** Why the action is unavailable; the hover text while disabled. */
  reason?: string | null;
  onClick?: () => void;
  title?: string;
  ariaPressed?: boolean;
  /** OpenBridge's full width: the painted button fills its box, not only the host. */
  fullWidth?: boolean;
  /** A look class on the ObcButton host: ui-link for a button that opens another page (CHG-183). */
  className?: string;
  children: React.ReactNode;
}> = ({ variant = 'normal', disabled, reason, onClick, title, ariaPressed, fullWidth, className, children }) => {
  const id = useId();
  const showReason = !!disabled && !!reason;
  return (
    <span className="cpm-reasoned" title={showReason ? reason! : undefined}>
      <ObcButton variant={variant} className={className} disabled={disabled} fullWidth={fullWidth} onClick={onClick} title={showReason ? reason! : title}
        aria-describedby={showReason ? id : undefined} aria-pressed={ariaPressed}>
        {children}
      </ObcButton>
      {showReason && <span id={id} className="ui-sr">{reason}</span>}
    </span>
  );
};

export default ReasonedButton;
