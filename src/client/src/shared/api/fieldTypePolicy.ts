/** Политика определения из реестра типов полей. */
export interface FieldTypePolicy {
  module?: string;
  editLevel?: 'Open' | 'Extendable' | 'Closed';
  isSystemManaged?: boolean;
  definitionEditable?: boolean;
}
