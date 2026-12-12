import activity from '../../../mobile/app/src/main/java/ru/bimhouse/crg/field/entry/EntryActivity.kt?raw';
import type { CSSProperties } from 'react';

// Read the roles from the Compose theme that the Field activity actually applies.
export function fieldTheme(theme: 'light' | 'dark'): CSSProperties {
  const marker = theme === 'light' ? 'dayColors = lightColorScheme(' : 'nightColors = darkColorScheme(';
  const source = activity.split(marker)[1]?.split('\n)')[0] ?? '';
  const roles = Object.fromEntries([...source.matchAll(/(\w+) = Color(?:\(0xFF([0-9A-F]{6})\)|\.White)/g)]
    .map(([, name, value]) => ['--md-sys-color-' + name.replace(/[A-Z]/g, letter => '-' + letter.toLowerCase()), '#' + (value ?? 'FFFFFF')]));
  return roles as CSSProperties;
}
