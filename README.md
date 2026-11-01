# MP4 Enterprise

Planning a local, evidence-first MP4 inspection, validation, and best-effort
recovery workstation for streaming operators.

**Status: research and design proposal, not an implemented application.**
The intended desktop is C# / WinForms, backed by an isolated processing process
also usable without a GUI through structured job files. An embedded .NET API
is not a product requirement.
The initial focus is H.264/AVC and AAC in MP4, including damaged files.

## Design documents

- [Product scope and operator experience](docs/product-plan.md)
- [Core architecture, ownership, and data models](docs/architecture.md)
- [Research, sources, and unresolved questions](docs/research.md)
- [Implementation slices and release gates](docs/implementation-plan.md)

The central promise is not "every file can be fixed." It is to explain what is
known, locate damage, recover what the evidence supports, and make every change
and uncertainty visible while leaving original files untouched.

No application license or third-party binary distribution policy has been
selected yet. Referencing an upstream project does not grant permission to
redistribute its code, binaries, or sample media.
