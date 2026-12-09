export function FieldTypeUsage({ usedByNames }: { usedByNames: string[] }) {
  if (usedByNames.length === 0) return null;
  return (
    <div>
      <p className="mb-1.5 font-medium">Тип используется в схемах — сначала уберите поля этого типа:</p>
      <ul className="list-disc pl-4 space-y-0.5">
        {usedByNames.map(n => <li key={n}>{n}</li>)}
      </ul>
    </div>
  );
}
