// Split (checkpoint) columns found in an uploaded results file, for the Data Review step.
//
// Each parsed row carries `splits`: { [column heading]: time }. Every section (course-variant
// group) has its own columns; the admin's changes to them are kept as `splitSettings`:
// { [groupKey]: { [heading]: { name?, kind?, include? } } }.

export const SPLIT_KINDS = [
  { value: 'Elapsed', label: 'Time since the start' },
  { value: 'Segment', label: 'Time for this leg only' },
];

const same = (a, b) => (a || '').trim().toLowerCase() === (b || '').trim().toLowerCase();

/** The course's existing split with this name or alias and kind, if any (mirrors RaceVariantSplit.Matches). */
export const findCourseSplit = (courseSplits, name, kind) =>
  (courseSplits || []).find(
    (s) => s.kind === kind && (same(s.name, name) || (s.aliases || []).some((a) => same(a, name)))
  ) || null;

/**
 * True when a non-blank split isn't a time the server will accept (SplitRules.ParseTime):
 * MM:SS or H:MM:SS, with optional decimals.
 */
export function isInvalidSplitTime(value) {
  const text = String(value ?? '').trim();
  if (!text) return false;
  const match = /^(?:(\d{1,2}):)?(\d{1,3}):(\d{2})(?:[.,]\d{1,7})?$/.exec(text);
  return !match || Number(match[3]) > 59 || (match[1] !== undefined && Number(match[2]) > 59);
}

/**
 * A section's split columns with the admin's changes applied: heading -> name, kind, include.
 * Until the admin names one, it takes the matching course split's name, or its own heading.
 */
export function splitColumnsFor(rows, settings, courseSplits) {
  const kinds = new Map(); // heading -> detected kind, in file order
  for (const row of rows) {
    for (const [label, kind] of Object.entries(row.splitKinds || {})) {
      if (!kinds.has(label)) kinds.set(label, kind);
    }
  }
  return Array.from(kinds, ([label, detectedKind]) => {
    const chosen = settings?.[label] || {};
    const kind = chosen.kind ?? detectedKind;
    const known = findCourseSplit(courseSplits, chosen.name ?? label, kind);
    return {
      label,
      kind,
      name: chosen.name ?? known?.name ?? label,
      include: chosen.include ?? true,
      isExisting: !!known,
      count: rows.filter((r) => String(r.splits?.[label] ?? '').trim()).length,
    };
  });
}

/** Why a section's split columns can't be saved yet, or null. */
export function splitColumnsError(rows, columns) {
  const included = columns.filter((c) => c.include && c.count > 0);
  if (included.some((c) => !c.name.trim())) return 'Every split needs a name (or untick it to leave it out).';
  for (let i = 0; i < included.length; i++) {
    for (let j = i + 1; j < included.length; j++) {
      const [a, b] = [included[i], included[j]];
      // Men's and women's sections may word one split differently, but a runner has one time per split
      const bothOnARow = rows.some(
        (r) => String(r.splits?.[a.label] ?? '').trim() && String(r.splits?.[b.label] ?? '').trim()
      );
      if (a.kind === b.kind && same(a.name, b.name) && bothOnARow) {
        return `"${a.label}" and "${b.label}" are both named "${a.name}". Give them different names.`;
      }
    }
  }
  return null;
}
