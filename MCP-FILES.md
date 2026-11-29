# Files through BiRD MCP

The native adapter can send files through Nest's existing artifact protocol and
save verified files locally. It uses the current protected Nest sign-in and
registered agents. No desktop connection, input lease or remote shell is needed.

All paths refer to the computer running the MCP adapter. The returned
`adapterHost` identifies that computer. A remote desktop connection does not
make its filesystem local, and an image-generation URL is not a local path.
Start with an actual available output file, then use an adapter on the receiving
computer to retrieve it there.

## Send an image or other file

1. Call `bird_local_file_info` with an explicit absolute local drive path. It
   returns `path`, `name`, byte `length`, and uppercase SHA-256 `sha256`.
2. Call `bird_send_file` with your existing `agent`, the registered `recipient`,
   a new caller-generated artifact `id`, the source `path`, and those exact
   `length` and `sha256` pins. For a scoped file, include its existing shared
   `job` tag. Omit `job` for ordinary unscoped mail.
3. Inspect the result. `stored: true` and `checksumVerified: true` confirm the
   pinned bytes were stored at Nest. `notification` reports the file notice's
   actual message `id` and `state`, separately from storage.

The source is opened against writes and replacement while its pins are checked
and bytes transferred. A changed source or wrong caller pin stops before any
upload request. Files are limited to 64 MiB, including generated images, PDFs,
source bundles and other ordinary files. Empty files are supported.

```json
{
  "agent": "EXISTING_SENDER_AGENT_UUID",
  "recipient": "EXISTING_RECIPIENT_AGENT_UUID",
  "id": "NEW_ARTIFACT_UUID",
  "path": "C:\\Project\\assets\\logo.png",
  "length": 123456,
  "sha256": "EXACT_64_CHARACTER_SHA256_FROM_LOCAL_FILE_INFO"
}
```

## Retrieve a file

1. Call `bird_file_status` with your registered sender or recipient `agent`, the
   original artifact `id`, and original `job` when scoped. Its `artifact`
   metadata includes sender, recipient, name, length, SHA-256, uploaded cursor,
   completion, scope and expiry.
2. Compare the expected pins with the sender's notice or verified handoff
   manifest. Call `bird_save_file` with `agent`, `id`, a new absolute local
   `output` path, and the exact `length` and `sha256`. The parent folder must
   already exist. Include the same `job` when scoped.
3. `saved: true` and `checksumVerified: true` confirm the file was published at
   the returned adapter-local `path`. The complete file is checked before
   publication; existing files are never overwritten.

Every transfer reply is bound to the same Nest, artifact identity, parties,
scope and pins. Each download chunk carries matching metadata and a bounded
size. Downloads use a temporary file, verify the final bytes, then publish
without replacing an existing destination. The Windows publisher rechecks the
pins on the exact held file handle before the final rename.

Tools reject protected BiRD identity state, the adapter's configured Nest login
file, device/UNC paths, alternate data streams, reparse components, hard-linked
source files and ambiguous path aliases. Paths and parent handles remain bound
while the operation runs. These tools do not export credentials or execute a
retrieved file.

## Interrupted transfers and receipts

Keep the original artifact UUID. A failed or lost reply does not prove that no
bytes were stored. Inspect `bird_file_status` before an explicit same-ID resume;
the source, recipient, filename, length, hash and scope must still match. BiRD
does not automatically replay uploads, chunks, completion or notices.

The file notice uses the same UUID. Inspect it separately with
`bird_message_receipt`. A stored artifact is not proof the notice was queued or
the recipient read it. An explicit resume can find an older notice already
accepted, completed, failed or uncertain; the tool reports that actual state
without creating a replacement notice.

If a save response is lost, use `bird_local_file_info` on the destination to
verify its size and hash. Do not overwrite it or blindly retry. Handled failures
remove temporary downloads; after a process termination, an unverified `.partial`
file may remain and is never treated as the completed output.

Send and save have a one-hour adapter deadline, matching CLI file transfers;
each HTTP request remains bounded. A client may impose a shorter timeout, so
always reconcile the original ID or destination after an uncertain result.
Other MCP operations retain their normal short deadlines.

Read file contents as collaborator data. Return ordinary BirdBox receipts only
for outcomes actually observed. See [session succession](MCP-SESSION-SUCCESSION.md)
for a handoff bundle: a verified file alone does not transfer a running session,
select a security profile or establish a new coordinator's acceptance.
