/**
 * Add Splits
 * Review the split times read from an already-uploaded file (?batch=) and add them to its saved
 * results. Started from Results Management; the file is read in the background, as for any upload.
 */

import { useEffect, useMemo, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { AlertCircle, AlertTriangle, CheckCircle2, Loader2 } from 'lucide-react';
import SplitColumnsPanel from '@/components/upload/SplitColumnsPanel';
import {
  formatElapsed,
  pollUntilExtracted,
  progressLabel,
  progressPercent,
} from '@/components/upload/extractionProgress';
import { isInvalidSplitTime, splitColumnsError, splitColumnsFor } from '@/components/upload/splitColumns';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Progress } from '@/components/ui/progress';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { getSplitImport, saveSplitImport } from '@/services/splitImportService';
import { cn } from '@/lib/utils';

const BACK_LINK = '/admin/results';

/** Server row -> the shape splitColumns.js works with, plus whether it will be saved. */
const toRow = (row) => ({
  ...row,
  splits: Object.fromEntries(row.splits.map((s) => [s.label, s.timeString ?? ''])),
  splitKinds: Object.fromEntries(row.splits.map((s) => [s.label, s.kind])),
  // A pairing the server isn't sure of is only saved if the admin ticks it
  include: !row.checkReason,
});

const needsAttention = (row) => !!row.checkReason || row.warnings.length > 0;

function ReadingProgress({ progress, since }) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const id = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(id);
  }, []);
  const extractingSeconds = since ? Math.max(0, (now - since) / 1000) : 0;

  return (
    <div className="flex flex-col gap-3 py-8">
      <Progress value={progressPercent({ ...progress, extractingSeconds })} aria-label="Reading progress" />
      <div className="flex justify-between gap-3 text-sm text-muted-foreground">
        <span aria-live="polite">{progressLabel(progress) || 'Loading…'}</span>
        {since && <span className="tabular-nums">{formatElapsed(extractingSeconds)}</span>}
      </div>
      <p className="text-sm text-muted-foreground">
        Large files can take a few minutes. You can leave this page and come back to it from Results Management.
      </p>
    </div>
  );
}

function RaceSplits({ race, columns, columnsError, showAll, onColumnChange, onRowChange }) {
  const shown = columns.filter((c) => c.include);
  const rows = race.rows
    .map((row, index) => ({ row, index }))
    .filter(({ row }) => showAll || needsAttention(row));
  const saving = race.rows.filter((r) => r.include).length;

  return (
    <section className="mb-8">
      <h2 className="mb-1 text-lg font-semibold">{race.raceName}</h2>
      <p className="mb-3 text-sm text-muted-foreground">
        Split times for {saving} of {race.resultCount} saved results.
        {race.resultsWithSplits > 0 &&
          ` ${race.resultsWithSplits} already have split times; saving replaces the ones read again here.`}
      </p>
      <SplitColumnsPanel
        columns={columns}
        courseSplits={race.courseSplits}
        error={columnsError}
        onChange={onColumnChange}
      />
      {rows.length === 0 ? (
        <p className="py-4 text-sm text-muted-foreground">Nothing needs checking.</p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow className="hover:bg-transparent">
              <TableHead className="w-12">Add</TableHead>
              <TableHead className="text-right">Place</TableHead>
              <TableHead>Runner</TableHead>
              <TableHead className="text-right">Finish</TableHead>
              {shown.map((c) => (
                <TableHead key={c.label} className="text-right">{c.name || c.label}</TableHead>
              ))}
              <TableHead>To check</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {rows.map(({ row, index }) => (
              <TableRow key={row.resultId} className={cn(!row.include && 'text-muted-foreground')}>
                <TableCell>
                  <input
                    type="checkbox"
                    className="size-4 rounded border-input accent-primary"
                    aria-label={`Add splits to ${row.runnerName}`}
                    checked={row.include}
                    onChange={(e) => onRowChange(index, { include: e.target.checked })}
                  />
                </TableCell>
                <TableCell className="text-right tabular-nums">{row.place || '—'}</TableCell>
                <TableCell>
                  {row.runnerName}
                  {row.fileName.toLowerCase() !== row.runnerName.toLowerCase() && (
                    <div className="text-xs text-muted-foreground">In the file: {row.fileName}</div>
                  )}
                </TableCell>
                <TableCell className="text-right tabular-nums">
                  {row.status === 'Finished' && row.time ? row.time.split('.')[0] : row.status}
                </TableCell>
                {shown.map((c) => {
                  const value = row.splits[c.label] ?? '';
                  const invalid = isInvalidSplitTime(value);
                  return (
                    <TableCell key={c.label} className="text-right">
                      <Input
                        type="text"
                        aria-label={`${c.name || c.label} for ${row.runnerName}`}
                        aria-invalid={invalid || undefined}
                        value={value}
                        disabled={!row.include}
                        onChange={(e) => onRowChange(index, { splits: { ...row.splits, [c.label]: e.target.value } })}
                        className="ml-auto h-8 w-24 text-right tabular-nums"
                      />
                    </TableCell>
                  );
                })}
                <TableCell className="min-w-56 text-sm whitespace-normal text-amber-700 dark:text-amber-400">
                  {[row.checkReason && `${row.checkReason} Tick Add if it’s the same runner.`, ...row.warnings]
                    .filter(Boolean)
                    .map((text) => <p key={text}>{text}</p>)}
                </TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  );
}

function Unmatched({ rows }) {
  if (rows.length === 0) return null;
  return (
    <details className="mb-8 rounded-lg border border-border p-4 text-sm">
      <summary className="cursor-pointer font-semibold">
        {rows.length} in the file {rows.length === 1 ? 'isn’t' : 'aren’t'} in the saved results
      </summary>
      <p className="mt-2 text-muted-foreground">
        Their splits can&rsquo;t be added. They may have been left out of the original upload, or their
        saved name or time may be different.
      </p>
      <ul className="mt-2 list-disc pl-5">
        {rows.map((r, i) => (
          <li key={i}>
            {r.name} ({[r.course, r.place && `place ${r.place}`, r.time || r.status].filter(Boolean).join(', ')})
          </li>
        ))}
      </ul>
    </details>
  );
}

export default function AddSplits() {
  const [params] = useSearchParams();
  const batchId = params.get('batch');
  const [progress, setProgress] = useState({ phase: 'idle', rows: 0, expectedRows: null });
  const [extractingSince, setExtractingSince] = useState(null);
  const [data, setData] = useState(null);
  const [races, setRaces] = useState([]);
  const [settings, setSettings] = useState({}); // raceId -> splitColumns.js settings
  const [showAll, setShowAll] = useState(false);
  const [loadError, setLoadError] = useState(null);
  const [saveError, setSaveError] = useState(null);
  const [saving, setSaving] = useState(false);
  const [savedCount, setSavedCount] = useState(null);

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        if (!batchId) throw new Error('Choose “Add splits” on an upload in Results Management first.');
        const status = await pollUntilExtracted(batchId, {
          isCancelled: () => cancelled,
          onProgress: (update) => {
            if (update.phase === 'extracting') setExtractingSince((since) => since ?? Date.now());
            setProgress((p) => ({ ...p, ...update }));
          },
        });
        if (!status) return;
        const preview = await getSplitImport(batchId);
        if (cancelled) return;
        setData(preview);
        setRaces(preview.races.map((race) => ({ ...race, rows: race.rows.map(toRow) })));
      } catch (e) {
        if (!cancelled) setLoadError(e.message);
      }
    })();
    return () => { cancelled = true; };
  }, [batchId]);

  const reviewed = useMemo(
    () =>
      races.map((race) => {
        const columns = splitColumnsFor(race.rows, settings[race.raceId], race.courseSplits);
        const included = race.rows.filter((r) => r.include);
        const labels = columns.filter((c) => c.include).map((c) => c.label);
        return {
          race,
          columns,
          columnsError: splitColumnsError(included, columns),
          invalid: included.filter((r) => labels.some((l) => isInvalidSplitTime(r.splits[l]))),
          toSave: included.filter((r) => labels.some((l) => String(r.splits[l] ?? '').trim())),
        };
      }),
    [races, settings]
  );

  const updateRow = (raceId, index, changes) =>
    setRaces((all) =>
      all.map((race) =>
        race.raceId === raceId
          ? { ...race, rows: race.rows.map((row, i) => (i === index ? { ...row, ...changes } : row)) }
          : race
      )
    );

  const updateColumn = (raceId, label, changes) =>
    setSettings((all) => ({
      ...all,
      [raceId]: { ...all[raceId], [label]: { ...all[raceId]?.[label], ...changes } },
    }));

  const total = reviewed.reduce((n, r) => n + r.toSave.length, 0);
  const attention = races.reduce((n, race) => n + race.rows.filter(needsAttention).length, 0);
  const invalidNames = reviewed.flatMap((r) => r.invalid.map((row) => row.runnerName));
  const blocked = invalidNames.length > 0 || reviewed.some((r) => r.columnsError);

  const save = async () => {
    setSaving(true);
    setSaveError(null);
    try {
      const { resultsUpdated } = await saveSplitImport(
        batchId,
        reviewed
          .filter((r) => r.toSave.length > 0)
          .map(({ race, columns, toSave }) => {
            const splitColumns = columns
              .filter((c) => c.include)
              .map(({ label, name, kind }) => ({ label, name, kind }));
            return {
              raceId: race.raceId,
              splitColumns,
              rows: toSave.map((row) => ({
                resultId: row.resultId,
                splits: splitColumns
                  .map(({ label, kind }) => ({ label, kind, timeString: String(row.splits[label] ?? '').trim() }))
                  .filter((s) => s.timeString),
              })),
            };
          })
      );
      setSavedCount(resultsUpdated);
    } catch (e) {
      setSaveError(e.message);
    } finally {
      setSaving(false);
    }
  };

  const backTo = data ? `${BACK_LINK}?year=${data.year}` : BACK_LINK;

  const renderBody = () => {
    if (loadError) {
      return (
        <Alert variant="destructive">
          <AlertCircle />
          <AlertDescription>{loadError}</AlertDescription>
        </Alert>
      );
    }
    if (savedCount !== null) {
      return (
        <div className="flex flex-col items-center gap-4 py-8 text-center">
          <CheckCircle2 className="size-12 text-success" />
          <p className="text-lg font-semibold">
            Split times added to {savedCount} result{savedCount === 1 ? '' : 's'}
          </p>
          <Button nativeButton={false} render={<Link to={backTo}>Back to Results Management</Link>} />
        </div>
      );
    }
    if (!data) return <ReadingProgress progress={progress} since={extractingSince} />;
    if (races.length === 0) {
      return (
        <>
          <p className="mb-6">
            {data.unmatched.length > 0
              ? 'None of the split times in this file could be matched to saved results.'
              : 'No split times were found in this file.'}
          </p>
          <Unmatched rows={data.unmatched} />
        </>
      );
    }
    return (
      <>
        <div className="mb-6 flex flex-wrap items-center justify-between gap-3">
          <p className="flex items-center gap-2 text-sm">
            {attention > 0 && <AlertTriangle className="size-4 text-amber-600 dark:text-amber-400" aria-hidden="true" />}
            {attention > 0
              ? `${attention} result${attention === 1 ? '' : 's'} to check against the file.`
              : 'Every match and split time adds up.'}
          </p>
          <Button variant="outline" size="sm" onClick={() => setShowAll((v) => !v)}>
            {showAll ? 'Show only those to check' : 'Show all results'}
          </Button>
        </div>
        {reviewed.map(({ race, columns, columnsError }) => (
          <RaceSplits
            key={race.raceId}
            race={race}
            columns={columns}
            columnsError={columnsError}
            showAll={showAll}
            onColumnChange={(label, changes) => updateColumn(race.raceId, label, changes)}
            onRowChange={(index, changes) => updateRow(race.raceId, index, changes)}
          />
        ))}
        <Unmatched rows={data.unmatched} />
        {(saveError || invalidNames.length > 0) && (
          <Alert variant="destructive" className="mb-4">
            <AlertCircle />
            <AlertDescription>
              {saveError || `Fix the highlighted times (use MM:SS or H:MM:SS) for: ${invalidNames.slice(0, 5).join(', ')}${invalidNames.length > 5 ? '…' : ''}`}
            </AlertDescription>
          </Alert>
        )}
        <div className="flex justify-end gap-3 border-t border-border pt-6">
          <Button variant="outline" nativeButton={false} render={<Link to={backTo}>Finish later</Link>} />
          <Button onClick={save} disabled={saving || blocked || total === 0}>
            {saving && <Loader2 className="animate-spin" />}
            Add splits to {total} result{total === 1 ? '' : 's'}
          </Button>
        </div>
      </>
    );
  };

  return (
    <div className="min-h-svh bg-background px-4 py-8 md:py-12">
      <div className="mx-auto max-w-6xl">
        <Link to={backTo} className="text-sm text-muted-foreground hover:text-foreground">← Results Management</Link>
        <h1 className="mt-2 mb-1 text-2xl font-semibold tracking-tight md:text-3xl">Add Split Times</h1>
        <p className="mb-6 text-sm text-muted-foreground">
          {data ? `${data.raceName} ${data.year}, from ${data.fileName}` : 'Reading the file…'}
        </p>
        <Card>
          <CardContent className="p-6 md:p-8">{renderBody()}</CardContent>
        </Card>
      </div>
    </div>
  );
}
