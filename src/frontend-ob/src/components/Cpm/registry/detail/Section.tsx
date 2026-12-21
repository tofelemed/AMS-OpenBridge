/**
 * CHG-201: the Loop detail page's card. A panel (the redesigned pages' panel: 12 px radius, 20 px padding, the quiet border) with
 * its 18 px title and an optional pill or action at the head's end; `Fact` rows are even label / value pairs, the value
 * left-aligned as the approved mockup draws them.
 * CHG-451 (owner review 21 Dec 2026): the card's "?" went; `EditButton` is the small Edit at a card's head that opens Edit loop
 * on that card's tab.
 */
import React, { useId } from 'react';
import { ObcButton } from '@oicl/openbridge-webcomponents-react/components/button/button';
import './detail.css';

export const Section: React.FC<{
  title: string;
  /** A ? beside the title (Role settings only; the registry pages have none). */
  help?: React.ReactNode;
  end?: React.ReactNode;
  wide?: boolean;
  children: React.ReactNode;
}> = ({ title, help, end, wide, children }) => {
  const id = useId();
  return (
    <section className={`cpm-surface cpm-reg-section${wide ? ' cpm-reg-section--wide' : ''}`} aria-labelledby={id}>
      <div className="cpm-reg-section__head">
        <h2 id={id} className="cpm-reg-section__title">{title}</h2>
        {help}
        {end && <span className="cpm-reg-section__end">{end}</span>}
      </div>
      {children}
    </section>
  );
};

/** A card's Edit: opens Edit loop on that card's tab. */
export const EditButton: React.FC<{ onClick: () => void }> = ({ onClick }) => (
  <ObcButton variant="flat" onClick={onClick}>Edit</ObcButton>
);

/** One label / value row. */
export const Fact: React.FC<{ label: string; children: React.ReactNode }> = ({ label, children }) => (
  <div className="cpm-reg-kv">
    <span className="cpm-reg-kv__label">{label}</span>
    <span className="cpm-reg-kv__value">{children}</span>
  </div>
);

/** A muted line under a card's rows. */
export const Note: React.FC<{ children: React.ReactNode }> = ({ children }) => <p className="cpm-reg-note">{children}</p>;
