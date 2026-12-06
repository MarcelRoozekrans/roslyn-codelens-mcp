namespace RoslynCodeLens.Tools;

// How one normal path from a disposable local's declaration ends. The order is the severity:
// a worse outcome is greater, so the outcome for the local is the greatest over its paths.
internal enum PathOutcome { Released, Transferred, Leaked }
