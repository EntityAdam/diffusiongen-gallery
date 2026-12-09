# Collections and sets

The organization workspace follows Collection → Sets → Media. Collections and sets can exist without media. A media record has one optional `SetId`; `Collections` is a compatibility projection of the owning collection name for existing gallery filters.

Collection definitions are encrypted settings (`collection-hierarchy:v1`). Placement, ordering, cascading name projections and saved collection filters commit in the same transaction. SQLite uses the existing encrypted record envelope. Turso's ordered DbUp migration adds typed placement columns to its encrypted database. Backups include both definitions and media placement.

On first adoption, single legacy memberships become an `Imported media` set in their collection. Ambiguous memberships retain every prior name in `LegacyCollections` and appear in Unorganized for explicit placement. Moving one clears those migration hints; Undo restores them. Nothing chooses between multiple old assignments automatically.

Deleting a collection or set preserves files, tags and ratings, returning affected media to Unorganized. Undo restores organization only, preserving subsequent tag/rating/description edits. A later organization change or removal of affected media invalidates that Undo token rather than overwriting newer work.

Open a collection and choose **Split into new gallery** to move it to a standalone encrypted gallery. Choose a new folder under an existing parent on a local drive and set a destination passphrase. The split includes every set in that collection and its media, including Trash, and preserves order, thumbnails, tags, ratings, and other media metadata. The new gallery starts with default gallery-wide settings.

The destination is published only after its media has been copied and verified. The source then removes the collection and its catalog records in one transaction and queues deletion of its gallery copies. Space occupied by those copies is reclaimed as the drive queue runs. Original import files stay in place. Save the destination recovery words, then lock the source gallery and select the new gallery from the **Galleries** picker.

In the destination gallery, open **Collections → Import collection**, unlock a source gallery, and choose one collection. The preview counts new media and duplicates using the same source fingerprint as file ingestion.

- **Media only** puts new media in Unorganized with fresh curation. Existing duplicates keep their destination metadata and placement.
- **Keep source data** imports the collection, sets, order, metadata, and Trash status. The destination keeps each duplicate's ID and encrypted file, adopts the source metadata, and moves the item into the imported set. A collection name collision rejects the import. For duplicates with different stored renditions, **Media only** keeps the destination rendition.

Confirming either mode consumes the source collection automatically after the destination commit. The source gallery keeps its other collections, and original import files stay in place. If the import is interrupted after the destination commits, reopen **Import collection** and unlock the same source to resume cleanup. The destination checks that its imported media is still present before removing source records. File deletions that need retry remain in the source drive queue.

The Organize drawer, fullscreen and guided review share `CollectionDestinationDialog`. It uses the existing Advanced Select for both collection and scoped set selection, with explicit inline creation. Fullscreen/review `C` opens this picker; `T` edits tags and `1–5` rate. Quick edits do not advance the review queue.

Destination AI only proposes an existing set within the selected collection, using available descriptions and tags. Its system prompt is saved under Settings → LLM endpoints. A suggestion requires user selection and an explicit Move; unknown set IDs are rejected.

The approved design and interaction specification are in [Figma](https://www.figma.com/design/N8p6b65oOuGKvAWmxbGBs2/Advanced-Select?node-id=17-239).
