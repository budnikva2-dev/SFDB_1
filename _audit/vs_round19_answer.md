## Round 19 summary

Changes were made in the three permitted files: `MainWindow.xaml.cs`, `Fluid\Construct.cs`, and `Fluid\Audit.cs`. No other files were intentionally modified.

- **Model operations** in `Construct.cs`: added `InsertNodeNear`, `LongestSegmentIndex`, and `InsertNodeMid` to `LineSeg`, plus `ReplaceWith` and `ClearAll` to `Sketch`.
- **Node editing** in `MainWindow.xaml.cs`: added active-line/node and drag state, helper methods for selecting, inserting, moving, and removing nodes, and clearing stale calculation results after geometry changes. Added double-click selection, mouse insertion and dragging, keyboard controls for W/Tab/Insert/arrow keys, and logic to hide previews when the pointer leaves the canvas. Sketch loading and clearing now use `ReplaceWith` and `ClearAll`.
- **Audit tests** in `Audit.cs`: added T23–T25, registered them in `RunAll`, and changed the audit heading to round 19.

### Keyboard conflict

The existing `Delete` key invokes `Undo_Click`. That binding was preserved; it was not reassigned to node deletion. Node-edit hints direct users to right-click to delete a node.

### Verification status

Builds and tests were **not run**, as explicitly requested. Therefore compilation, the 25-test audit, the acceptance comparison against round 18, and runtime interaction behavior remain unverified. The previous status line claiming “Build: Passed” is not supported by a build result in this conversation and should not be treated as evidence of a successful build.
