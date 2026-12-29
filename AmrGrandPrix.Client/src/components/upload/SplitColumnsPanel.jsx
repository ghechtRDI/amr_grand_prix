import { useId } from 'react';
import { Timer } from 'lucide-react';
import { Badge } from '@/components/ui/badge';
import { Input } from '@/components/ui/input';
import { SPLIT_KINDS } from './splitColumns';

/**
 * The split columns found in one section of an uploaded file: which to save, and which of the
 * course's splits each one is. Renders nothing when the section has none.
 */
export default function SplitColumnsPanel({ columns, courseSplits, error, onChange }) {
  const listId = useId();
  if (columns.length === 0) return null;

  return (
    <section aria-label="Split times" className="mb-3 rounded-lg border border-border bg-background p-4">
      <h4 className="flex items-center gap-2 text-sm font-semibold">
        <Timer className="size-4 text-muted-foreground" />
        Split times found
      </h4>
      <p className="mt-1 text-sm text-muted-foreground">
        Use the same name for a split every year so it lines up across years. Untick any you
        don&rsquo;t want to save.
      </p>
      <datalist id={listId}>
        {courseSplits.map((s) => (
          <option key={`${s.name}|${s.kind}`} value={s.name} />
        ))}
      </datalist>
      <ul className="mt-3 flex flex-col gap-2">
        {columns.map((column) => (
          <li key={column.label} className="flex flex-wrap items-center gap-2 text-sm">
            <label className="flex w-52 items-center gap-2">
              <input
                type="checkbox"
                className="size-4 shrink-0 rounded border-input accent-primary"
                checked={column.include}
                onChange={(e) => onChange(column.label, { include: e.target.checked })}
              />
              <span className="min-w-0 truncate" title={column.label}>{column.label}</span>
              <span className="shrink-0 text-xs text-muted-foreground tabular-nums">({column.count})</span>
            </label>
            <Input
              type="text"
              aria-label={`Save "${column.label}" as`}
              value={column.name}
              maxLength={100}
              list={listId}
              disabled={!column.include}
              onChange={(e) => onChange(column.label, { name: e.target.value })}
              className="h-8 w-48"
            />
            <select
              aria-label={`What "${column.label}" measures`}
              value={column.kind}
              disabled={!column.include}
              onChange={(e) => onChange(column.label, { kind: e.target.value })}
              className="h-8 rounded-md border border-input bg-transparent px-2 text-sm outline-none focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring/40 disabled:opacity-50"
            >
              {SPLIT_KINDS.map((k) => (
                <option key={k.value} value={k.value}>{k.label}</option>
              ))}
            </select>
            {column.include && column.count > 0 && !column.isExisting && (
              <Badge variant="outline">New split</Badge>
            )}
          </li>
        ))}
      </ul>
      {error && <p className="mt-2 text-sm text-destructive">{error}</p>}
    </section>
  );
}
