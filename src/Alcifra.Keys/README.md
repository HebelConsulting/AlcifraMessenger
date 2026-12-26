# Alcifra.Keys

Opens CMS envelopes (S/MIME enveloped data) with the private key on a PIV hardware key, which never leaves it.

- `PivSession`: selects the PIV application, verifies the PIN, reads the key-management certificate (slot 9D), the
  key's version and serial number where it answers them, and performs the one private-key operation, over any
  `IApduTransport`. It also reads the key's **attestation** without the PIN: the slot's attestation certificate (ATTEST)
  and the key's attestation certificate (slot F9), which together prove a key was generated on the token.
- `EnvelopeOpener`: finds the recipient addressed to that certificate and opens the envelope: RSA key transport
  (PKCS#1 v1.5 and OAEP) or elliptic-curve key agreement (ECDH, X9.63 KDF, RFC 3394 key wrap).
- `IKeyConnector`: the one thing an app implements, connecting to the key over NFC or USB on its platform.
- `IEnvelopeKey` (0.4.0): the one private operation an envelope needs (ECDH, or RSA decryption), for a key that is NOT
  reached by APDUs — a key the operating system holds for a smart card, which asks for the PIN itself.
  `EnvelopeOpener.Open(envelope, key)` does every CMS step for it; `PivEnvelopeKey` is the APDU key behind the
  `Open(envelope, transport, pin)` overload.
- `EnvelopeRangeReader` (0.10.0): reads a plaintext range from an AES-CBC CMS envelope without decrypting the whole
  content. `EnvelopeHeader.TryParse` reads the ciphertext location from a bounded prefix, `RecipientInfosOf` cuts the
  complete recipient SET out of the same prefix, `EnvelopeOpener.OpenContentKey` unwraps the content key with an
  `IEnvelopeKey`, and `EnvelopeRangeReader` maps plaintext ranges to the ciphertext blocks that carry them — raw
  payloads (Messages files) and MIME parts (sealed documents) alike. `CertificateEnvelopeKey` wraps a software
  RSA or NIST-curve certificate for the ranged path.
- `EnvelopeRangeSource` (0.11.0): prepares the source before opening it — a bare CMS envelope stays as it is, while a
  strict-tier S/MIME message (`.p7m`) is unwrapped to a random-access view of the CMS inside its base64 body, so the
  same range reader reads strict deliveries. The MIME payload kind detects base64 or raw-body MIME from the part's
  own `Content-Transfer-Encoding`, so envelopes built locally and by the at-rest encryption service both read by
  ranges.

Apache License 2.0.
