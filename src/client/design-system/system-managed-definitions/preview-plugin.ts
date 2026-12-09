import { normalizePath, type Plugin } from 'vite';

const decoration = 'import { ProtectionNotice, SchemaProtection } from "@definition-preview";\n' +
  'import { inlineProtection } from "@definition-preview-state";\n';
const settings = '/src/features/settings/';

/** Меняем только подачу защиты. Политика, состояние форм и диалог подписи остаются штатными. */
export function definitionPreviewPlugin(): Plugin {
  return {
    name: 'bhs-definition-preview',
    enforce: 'pre',
    transform(code, id) {
      const file = normalizePath(id).split('?')[0];
      if (!file.includes(settings)) return;
      const name = file.slice(file.indexOf(settings) + settings.length);
      const source = code.replaceAll('\r\n', '\n');
      const edits = new Map<string, [string, string, number?][]>();

      edits.set('TypeDetail.tsx', [
        ['docType.isSystemManaged && <ManagedTypeStatus', 'docType.isSystemManaged && inlineProtection && <ManagedTypeStatus'],
        ['<SchemaLevelBanner level={docType.editLevel} module={docType.module} />',
          '{(!docType.isSystemManaged || inlineProtection) && <SchemaLevelBanner level={docType.editLevel} module={docType.module} />}\n' +
          '{docType.isSystemManaged && <ProtectionNotice slot="banner" level={docType.editLevel} captions />}'],
        ['<PropertiesEditor docType={docType}', '{docType.isSystemManaged && <ProtectionNotice slot="card" level={docType.editLevel} captions />}\n          <PropertiesEditor docType={docType}'],
      ]);
      edits.set('SchemaEditor.tsx', [
        ['{titleField && canEditTitles', '{docType.isSystemManaged && !inlineProtection && canEditTitles &&\n' +
          '        <SchemaProtection fields={docType.editLevel === "Closed" ? fields :\n' +
          '          fields.filter(field => field.locked || docType.editLevel === "Extendable" && field.origin === "module")} onPick={setTitleField} />}\n' +
          '      {titleField && canEditTitles'],
        ['onEditTitle={canEditTitles ? setTitleField : undefined}', 'onEditTitle={canEditTitles && (inlineProtection || !docType.isSystemManaged) ? setTitleField : undefined}'],
      ]);
      edits.set('FieldTypeDetailHeader.tsx', [
        ['    <DetailHeader dirty=', '    <>\n    <DetailHeader dirty='],
        ['{managed && <ManagedTypeStatus', '{managed && inlineProtection && <ManagedTypeStatus'],
        ['      } />\n  );', '      } />\n      {managed && <ProtectionNotice slot="banner" level={code === "classification-tree" ? "Extendable" : "Closed"} />}\n    </>\n  );'],
      ]);
      for (const page of ['PrimitiveTypesPage.tsx', 'EnumTypeDetail.tsx']) edits.set(page, [
        ['          <Card title="Параметры">', '          {type.isSystemManaged && <ProtectionNotice slot="card" level={type.editLevel} />}\n          <Card title="Параметры">'],
      ]);
      const changes = edits.get(name);
      if (!changes) return;
      return decoration + changes.reduce((body, [before, after, count = 1]) => {
        if (body.split(before).length !== count + 1)
          throw new Error('В макете изменился якорь ' + name + ': ' + before);
        return body.replaceAll(before, after);
      }, source);
    },
  };
}
