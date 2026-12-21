# Describe redo: repair commands and the table backend

Notes for running the describe redo and its repair commands (branch fix/describe-redo).

## Table backend

D1 (the dh-table Worker) is the only writer of the media table. Every command that works on the table opens it through `NodeConfig.OpenCommandTable` (`OpenTable`): with `INDEXNODE_TABLE_URL` + `INDEXNODE_TABLE_KEY` set it uses the Worker; only without them does it fall back to the Azure table through the SAS. `repair-faces`, `repair-pictures` and `source-classify` all go through it (tests: `CommandTableTests`). The key is passed in the environment of the launching command only and is never written to a file.

## repair-faces: a dry run is not a preview of an apply

`describe repair-faces --dry-run` and the apply both call the AI for the alias questions ("is this the same person as that character?"). The calls are live in both modes, and the model's answers vary between calls. So an apply can confirm aliases (and merge characters) that the dry run did not. Plainly: **the apply may confirm aliases the dry run did not, and may change rows the dry run did not.**

Seen on 2026-12-20 (five dramas): the dry run showed 5 row changes, 3 lead changes and 0 confirmed aliases; the apply gave 6 row changes, 3 lead changes and 1 confirmed alias (856D-1HLG4o: Xiao Lu merged into Wang Dahai's mother). The face changes themselves (mixed-cluster faces removed from the leads) matched.

If an apply must not confirm any alias, there is no flag for that yet: review the dry run's alias questions and the apply's `repair:faces` problem row (it names every merge), and repair the entry again if a merge is wrong.
