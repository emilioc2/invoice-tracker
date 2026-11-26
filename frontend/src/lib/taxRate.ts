// The UI works in percentages, the API in fractions (architecture.md's "Input precision and
// totals"). Rounding to the stored precision removes binary float residue, e.g. 14.975 / 100.

/** A percentage with at most 4 decimals as a fraction with at most 6. */
export function percentToFraction(percent: number): number {
  return Math.round(percent * 10000) / 1000000;
}

export function fractionToPercent(fraction: number): number {
  return Math.round(fraction * 1000000) / 10000;
}
