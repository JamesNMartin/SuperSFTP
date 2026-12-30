# Format of encrypted files

SuperSFTP encrypts names and contents before they leave the computer. This page describes the format, so that other programs can
read the files. The key `K` has 32 bytes, and people enter it as 64 hexadecimal digits.

HKDF, HMAC and all hashes use SHA-256. `Expand(key, info)` is HKDF-Expand to 32 bytes. Text is ASCII, and names are UTF-8.

## Names

Files and directories are encrypted one by one, so a path keeps its depth. S3 buckets keep their names.

1. `iv` is the first 16 bytes of `HMAC(Expand(K, "SuperSFTP name iv"), name)`.
2. `c` is the name, encrypted with AES-256-CBC, the key `Expand(K, "SuperSFTP name")`, `iv` and PKCS #7 padding.
3. The name on the server is `iv` + `c` in the URL-safe Base64 alphabet without `=`, and then `.ssftp`.

Whoever decrypts a name must calculate `iv` again and compare it. If it differs, the name belongs to another key.

## Contents

| Bytes | |
| --- | --- |
| 7 | `SSFTPEN` |
| 1 | version, 1 |
| 32 | random salt |
| the rest | blocks |

The key of a file is HKDF (extract and expand) with `Expand(K, "SuperSFTP content")` as input, the salt, and the first 8 bytes of
the file as info. Every block has 65,536 bytes of content, the last one 0 to 65,536, and is encrypted with AES-256-GCM. Its tag of
16 bytes follows it. An empty file has one empty block.

The nonce of a block has 12 bytes: 3 zero bytes, the number of the block from 0 as 8 bytes with the highest first, and 1 for the
last block or 0 for the others.

## What the server can still see

- how many files and directories there are, their sizes, times and permissions
- which files and directories have the same name in different places, because a name always gives the same result
- that a file was exchanged for another one, or an older one, that was encrypted with the same key; SuperSFTP cannot notice this
