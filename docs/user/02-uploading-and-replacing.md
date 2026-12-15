# Uploading and replacing

## Uploading

Admins upload, replace, download and delete ontologies on the data model page of
[PlatformConfig](https://github.com/gaeco-ekkodale/PlatformConfig); every signed-in user can read
them. Before anything is stored the file is checked: what it declares, which classes no guideline
declares, why it would be refused. It is refused when it cannot be read, declares no classes or
predicates, or its content exceeds 1008 KiB (the IFC 4.3 relation ontology needs about 400 KiB).

An ontology belongs to the package that brought it or to `admin`; only its owner replaces it.
When a package is uninstalled, its ontology stays and passes to the admin (archived); installing
the package again takes it back.

The upload is published as an event and the other services build their own view of it, so a
relation can take a moment to be offered after an upload.

## Replacing

Replacing narrows or widens what can be connected from then on. It does not delete relations that
already exist in the graph; removing a relation type is not a way to clean up data. Adding
relation types is safe.
