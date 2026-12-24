/**
 * Claims waiting for review (Admin only): what the user's profile says beside the runner record
 * they want linked to their account. Approving copies the user's birth date, preferred name, and
 * alternate names onto the runner, so all of them are shown.
 */

import { useState } from 'react';
import { Link } from 'react-router-dom';
import { AlertCircle, Check, UserX } from 'lucide-react';
import * as claimService from '@/services/claimService';
import { Alert, AlertDescription } from '@/components/ui/alert';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { Skeleton } from '@/components/ui/skeleton';
import { AlternateNameChips } from './shared';
import { formatDateOnly } from '@/lib/utils';

function Details({ title, rows }) {
  return (
    <div className="flex min-w-0 flex-col gap-1 text-sm">
      <div className="font-medium">{title}</div>
      <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-0.5 text-muted-foreground">
        {rows.map(([label, value]) => (
          <div key={label} className="contents">
            <dt>{label}</dt>
            <dd className="break-words text-foreground">{value || '—'}</dd>
          </div>
        ))}
      </dl>
    </div>
  );
}

function ClaimCard({ claim, busy, onDecide }) {
  const mismatches = claim.ageChecks.filter((c) => c.isMismatch).length;
  const replacesBirthDate = claim.runnerDateOfBirth && claim.runnerDateOfBirth !== claim.userDateOfBirth;

  return (
    <Card>
      <CardContent className="flex flex-col gap-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex flex-wrap items-center gap-2">
            {claim.matchConfidence != null && (
              <Badge variant="secondary">{Math.round(claim.matchConfidence * 100)}% match</Badge>
            )}
            {claim.ageChecks.length > 0 && (
              <Badge variant={mismatches ? 'destructive' : 'success'}>
                {mismatches
                  ? `Age differs in ${mismatches} of ${claim.ageChecks.length} results`
                  : `Age fits all ${claim.ageChecks.length} results`}
              </Badge>
            )}
            <span className="text-sm text-muted-foreground">
              Submitted {new Date(claim.requestedAt).toLocaleDateString()}
            </span>
          </div>
          <div className="flex flex-wrap gap-2">
            <Button size="sm" variant="outline" disabled={busy} onClick={() => onDecide(claim, false)}>
              <UserX /> Reject
            </Button>
            <Button size="sm" disabled={busy} onClick={() => onDecide(claim, true)}>
              <Check /> Approve
            </Button>
          </div>
        </div>
        <div className="grid grid-cols-1 gap-4 md:grid-cols-2">
          <Details
            title="User account"
            rows={[
              ['Email', claim.userEmail],
              ['Name', claim.userName],
              ['Preferred', claim.userPreferredName],
              ['Also known as', <AlternateNameChips key="names" names={claim.userAlternateNames} />],
              ['Gender', claim.userGender],
              ['Born', claim.userDateOfBirth && formatDateOnly(claim.userDateOfBirth)],
            ]}
          />
          <Details
            title="Runner"
            rows={[
              [
                'Name',
                <Link
                  key="name"
                  to={`/runners/${claim.runnerId}`}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="font-medium hover:underline"
                >
                  {claim.runnerName}
                </Link>,
              ],
              ['Gender', claim.runnerGender],
              ['Born', claim.runnerDateOfBirth && formatDateOnly(claim.runnerDateOfBirth)],
            ]}
          />
        </div>
        {replacesBirthDate && (
          <Alert variant="destructive">
            <AlertCircle />
            <AlertDescription>
              The runner has a different birth date on file. Approving replaces it with the user&rsquo;s.
            </AlertDescription>
          </Alert>
        )}
      </CardContent>
    </Card>
  );
}

/** `onDecided(text)` runs after a decision is saved; `onError(text)` when it fails. */
export default function ClaimsPanel({ claims, loading, error, onDecided, onError }) {
  const [busyId, setBusyId] = useState(null);

  const decide = async (claim, approve) => {
    setBusyId(claim.claimId);
    try {
      await (approve ? claimService.approveClaim(claim) : claimService.rejectClaim(claim));
      onDecided(
        approve
          ? `Linked ${claim.userEmail} to ${claim.runnerName}.`
          : `Rejected ${claim.userEmail}’s claim on ${claim.runnerName}.`
      );
    } catch (err) {
      onError(err.message);
    } finally {
      setBusyId(null);
    }
  };

  if (loading) return <Skeleton className="h-32 w-full" />;
  if (error) {
    return (
      <Alert variant="destructive">
        <AlertCircle />
        <AlertDescription>{error}</AlertDescription>
      </Alert>
    );
  }

  return (
    <div className="flex flex-col gap-3">
      <p className="text-sm text-muted-foreground">
        {claims.length === 0
          ? 'No claims are waiting for review.'
          : 'Users type in their own name and birth date, and results are public, so a good match doesn’t prove who someone is. If you’re unsure, email them before approving.'}
      </p>
      {claims.map((c) => (
        <ClaimCard key={c.claimId} claim={c} busy={busyId !== null} onDecide={decide} />
      ))}
    </div>
  );
}
