# Atom table and collection

The atom table (`src/Shumway.Core/AtomTable.cs`) gives every name its global,
stable id. [ADR-003](../architecture/adr/003-atom-three-tier-system.md) is the
design: the three tiers, the lookup tables, the claimants and when a collection
starts. This page says where each part is.

| Part | Where |
|---|---|
| The table, the tiers, the trigger, the sweep | `AtomTable.cs` |
| A claimant: its list, its busy state, its marks | `AtomClaimant.cs` |
| The set of ids a mark fills | `AtomMarkSet` |
| An activation's mark, and the domain of nested queries | `Activation.Atoms.cs` |
| What an engine holds beyond its activations | `PrologEngine.LinkedProgram.cs` (`HeldAtoms`) |
| The atoms of compiled code | `IlPromotionStore.Artifacts.cs` |
| A tool that works on ids outside an engine | `AtomTable.HoldCollections` |

## Finding a holder that no mark reaches

`SHUMWAY_ATOM_GC_THRESHOLD=20000` makes a collection due every few names, and
`SHUMWAY_ATOM_GC_POISON=1` keeps dead ids out of use, so that reading one
throws with the name it had. The whole test suite runs under both.
