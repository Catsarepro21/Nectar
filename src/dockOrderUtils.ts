/**
 * Reconciles the ordered list of active dock app identities while preserving
 * the previous array reference whenever the resulting identity list is unchanged.
 */
export function reconcileActiveOrder(prev: string[], nextIdentities: string[]): string[] {
  const existingPaths = prev.filter((p) => nextIdentities.includes(p));
  const addedPaths = nextIdentities.filter((p) => !prev.includes(p));
  const next = [...existingPaths, ...addedPaths];
  if (next.length === prev.length && next.every((id, i) => id === prev[i])) {
    return prev;
  }
  return next;
}
