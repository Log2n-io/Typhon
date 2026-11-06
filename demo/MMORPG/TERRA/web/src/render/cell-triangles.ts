// The cell-triangle convention, written once (review: it lived in both the mesh builder and the ground sampler).
// A cell has posts h00 (i, j), h10 (i+1, j), h01 (i, j+1), h11 (i+1, j+1); u, v ∈ [0, 1] across x and z.
//  - flip = false: diagonal (0,0)-(1,1); triangles (00, 01, 11) where v ≥ u, and (00, 11, 10) where v < u.
//  - flip = true:  diagonal (1,0)-(0,1); triangles (00, 01, 10) where u + v ≤ 1, and (10, 01, 11) beyond.
// Same meaning as Mmorpg.Terra.Bundle.ChunkData.DiagonalBits (bit set ⇒ flip) and ChunkBaker.ChooseDiagonal (D7).

/** The diagonal rule used where no stored bit exists (coarse LODs): join the flatter pair; ties keep (0,0)-(1,1). */
export function chooseFlip(h00: number, h10: number, h01: number, h11: number): boolean {
  return Math.abs(h10 - h01) < Math.abs(h00 - h11);
}

/** Height of the collision surface inside one cell. */
export function cellHeight(h00: number, h10: number, h01: number, h11: number, flip: boolean, u: number, v: number): number {
  if (!flip) {
    return v >= u ? h00 + (h11 - h01) * u + (h01 - h00) * v : h00 + (h10 - h00) * u + (h11 - h10) * v;
  }
  return u + v <= 1 ? h00 + (h10 - h00) * u + (h01 - h00) * v : h11 + (h01 - h11) * (1 - u) + (h10 - h11) * (1 - v);
}
