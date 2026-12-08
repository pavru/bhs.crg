import { useState } from 'react';
import { useClassificationGroups, useSaveClassificationGroup, type ClassificationGroupWrite } from '@/shared/api/classificationTrees';
import { useNomenclatureGroups, useSaveNomenclatureGroup } from '@/shared/api/nomenclatureGroups';
import type { CatalogTree } from '@/shared/api/systemCatalog';
import { useWorkTypeGroups, useWriteWorkTypeGroup } from '@/shared/api/workTypeGroups';
import { apiError } from '@/shared/utils/apiError';
import { Button } from '@/shared/ui/Button';
import { ClassificationGroupEditor } from './ClassificationGroupEditor';
import type { ClassificationGroup } from '@/shared/api/classificationTrees';

export function CatalogClassificationGroupEditor({ group, trees, initialTree, onClose }: {
  group: ClassificationGroup | null;
  trees: CatalogTree[];
  initialTree: string;
  onClose: () => void;
}) {
  const [tree, setTree] = useState(initialTree);
  const [current, setCurrent] = useState(group);
  const work = tree === 'work-type';
  const nomenclature = tree === 'nomenclature';
  const customGroups = useClassificationGroups(tree, !work && !nomenclature);
  const nomenclatureGroups = useNomenclatureGroups(nomenclature);
  const workGroups = useWorkTypeGroups(work);
  const customSave = useSaveClassificationGroup(tree);
  const nomenclatureSave = useSaveNomenclatureGroup();
  const workSave = useWriteWorkTypeGroup();
  const groups = work ? workGroups : nomenclature ? nomenclatureGroups : customGroups;
  const mutation = work ? workSave : nomenclature ? nomenclatureSave : customSave;

  function save(input: ClassificationGroupWrite) {
    const onSuccess = onClose;
    if (work) {
      const fields = { name: input.name, parentId: input.parentId };
      workSave.mutate(current ? { kind: 'update', group: current, ...fields } : { kind: 'create', ...fields }, { onSuccess });
    } else {
      (nomenclature ? nomenclatureSave : customSave).mutate(input, { onSuccess });
    }
  }

  return <ClassificationGroupEditor key={current?.version ?? 'new'}
    group={current} tree={groups.data ?? []} initialParent="" onClose={onClose}
    treeCode={tree} trees={trees} parentsReady={groups.isSuccess}
    parentsStatus={groups.isError
      ? <div role="alert" className="space-y-2 text-error">
        <p>{apiError(groups.error, 'Не удалось прочитать группы дерева')}</p>
        <Button variant="outlined" loading={groups.isFetching} onClick={() => void groups.refetch()}>Повторить чтение</Button>
      </div>
      : groups.isPending ? <p role="status">Загрузка групп…</p> : undefined}
    onTreeChange={code => { mutation.reset(); setTree(code); }}
    onReload={async id => {
      const fresh = await groups.refetch();
      if (fresh.isError) return;
      const latest = fresh.data?.find(row => row.id === id);
      if (!latest) return onClose();
      mutation.reset();
      setCurrent(latest);
    }}
    save={{ error: mutation.error, isError: mutation.isError, isPending: mutation.isPending, mutate: save }} />;
}
