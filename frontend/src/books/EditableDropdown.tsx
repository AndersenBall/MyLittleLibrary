import { useId, useRef, useState } from 'react';

export function EditableDropdown({ label, value, options, onChange, numeric = false, maxLength }: {
  label: string; value: string; options: string[]; numeric?: boolean; maxLength?: number;
  onChange: (value: string, input: HTMLInputElement) => void;
}) {
  const id = useId();
  const input = useRef<HTMLInputElement>(null);
  const [query, setQuery] = useState<string | null>(null);
  const [active, setActive] = useState(-1);
  const open = query !== null && options.length > 0;
  const normalize = (text: string) => text.replace(/[\s-]/g, '').toUpperCase();
  const matches = options.filter(option => normalize(option).includes(normalize(query ?? '')));
  function show(filter: string) { setQuery(filter); setActive(-1); }
  function choose(option: string) {
    onChange(option, input.current!);
    input.current?.focus();
    setQuery(null);
  }
  return <div className="review-field" onBlur={event => {
    if (!event.currentTarget.contains(event.relatedTarget)) setQuery(null);
  }}>
    <label htmlFor={id}>{label}</label>
    <div className="editable-dropdown">
      <input id={id} ref={input} value={value} placeholder="Unknown" inputMode={numeric ? 'numeric' : undefined} maxLength={maxLength} autoComplete="off"
        role={options.length ? 'combobox' : undefined} aria-autocomplete={options.length ? 'list' : undefined}
        aria-expanded={options.length ? open : undefined} aria-controls={open ? `${id}-options` : undefined}
        aria-activedescendant={open && matches[active] ? `${id}-option-${active}` : undefined}
        onClick={() => { if (!open && options.length) show(''); }}
        onChange={event => { onChange(event.currentTarget.value, event.currentTarget); show(event.currentTarget.value); }}
        onKeyDown={event => {
          if (event.key === 'Enter' && !event.nativeEvent.isComposing) {
            event.preventDefault();
            if (open && matches[active]) choose(matches[active]);
            setQuery(null);
            event.currentTarget.blur();
            return;
          }
          if (!options.length) return;
          if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault();
            if (!open) { setQuery(''); setActive(event.key === 'ArrowDown' ? 0 : options.length - 1); }
            else if (matches.length) {
              const next = event.key === 'ArrowDown' ? Math.min(active + 1, matches.length - 1) : active <= 0 ? matches.length - 1 : active - 1;
              setActive(next);
              document.getElementById(`${id}-option-${next}`)?.scrollIntoView({ block: 'nearest' });
            }
          } else if (event.key === 'Escape' && open) {
            event.preventDefault(); setQuery(null);
          }
        }} />
      {options.length > 0 && <button type="button" className="editable-dropdown-toggle" tabIndex={-1}
        aria-label={`Show ${label} suggestions`} aria-expanded={open}
        onMouseDown={event => event.preventDefault()} onClick={() => {
          input.current?.focus();
          if (open) setQuery(null); else show('');
        }} />}
    </div>
    {open && <ul id={`${id}-options`} className="editable-dropdown-menu" role="listbox" aria-label={`${label} suggestions`}>
      {matches.map((option, index) => <li key={option} id={`${id}-option-${index}`} role="option" aria-selected={index === active}
        onMouseDown={event => event.preventDefault()} onClick={() => choose(option)}>{option}</li>)}
      {!matches.length && <li role="presentation">No matching suggestions. Keep typing to enter your own.</li>}
    </ul>}
  </div>;
}
