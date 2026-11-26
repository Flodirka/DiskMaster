import React from 'react';
import { ChevronDown } from 'lucide-react';

export function SelectField({ children, ...props }) {
  return <span className="select-field">
    <select {...props} className="agdv-input">{children}</select>
    <ChevronDown size={16} strokeWidth={2} aria-hidden="true" />
  </span>;
}
