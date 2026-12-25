"""Pure-Python ECDSA over NIST P-256 with SHA-256 (stdlib only).

This module exists so release signing works in minimal CI images without
OpenSSL, Python cryptography, or Java. It implements:

* deterministic ECDSA nonce generation per RFC 6979 (HMAC-SHA256),
* IEEE P1363 raw r||s signatures (64 bytes) compatible with .NET
  ECDsa.SignData/VerifyData and TsubasaSharp.Rollout,
* SEC1, PKCS#8 and SubjectPublicKeyInfo DER/PEM key parsing/writing for P-256,
* P-256 key generation with the standard library secrets module.

Only P-256 is supported. Private keys are accepted from PEM text (PKCS#8
"PRIVATE KEY" or SEC1 "EC PRIVATE KEY") or raw DER; public keys from SPKI PEM
("PUBLIC KEY") or raw DER.
"""
from __future__ import annotations

import base64
import hashlib
import hmac
import re
import secrets


class P256Error(ValueError):
    """Raised for invalid P-256 keys, points, signatures, or DER/PEM input."""


_P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
_A = _P - 3
_B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
_N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
_GX = 0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296
_GY = 0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5
_G = (_GX, _GY)
_HASH = hashlib.sha256
_SCALAR_BYTES = 32

_OID_EC_PUBLIC_KEY = bytes.fromhex("2a8648ce3d0201")
_OID_PRIME256V1 = bytes.fromhex("2a8648ce3d030107")


def _field_inv(value: int) -> int:
    return pow(value % _P, _P - 2, _P)


def _scalar_inv(value: int) -> int:
    return pow(value % _N, _N - 2, _N)


def _on_curve(point: tuple[int, int]) -> bool:
    x, y = point
    return 0 <= x < _P and 0 <= y < _P and (y * y - (x * x * x + _A * x + _B)) % _P == 0


def _add(p1: tuple[int, int] | None, p2: tuple[int, int] | None) -> tuple[int, int] | None:
    if p1 is None:
        return p2
    if p2 is None:
        return p1
    x1, y1 = p1
    x2, y2 = p2
    if x1 == x2:
        if (y1 + y2) % _P == 0:
            return None
        lam = (3 * x1 * x1 + _A) * _field_inv(2 * y1) % _P
    else:
        lam = (y2 - y1) * _field_inv(x2 - x1) % _P
    x3 = (lam * lam - x1 - x2) % _P
    y3 = (lam * (x1 - x3) - y1) % _P
    return x3, y3


def _mul(k: int, point: tuple[int, int] | None = _G) -> tuple[int, int] | None:
    if point is None:
        return None
    if not 0 <= k < _N:
        k %= _N
    result = None
    addend = point
    while k:
        if k & 1:
            result = _add(result, addend)
        addend = _add(addend, addend)
        k >>= 1
    return result


def _bits2int(data: bytes) -> int:
    value = int.from_bytes(data, "big")
    excess = len(data) * 8 - 256
    return value >> excess if excess > 0 else value


def _int2octets(value: int) -> bytes:
    return value.to_bytes(_SCALAR_BYTES, "big")


def _bits2octets(data: bytes) -> bytes:
    z1 = _bits2int(data)
    z2 = z1 - _N if z1 >= _N else z1
    return _int2octets(z2)


def _rfc6979_nonces(secret: int, message: bytes):
    """Yield RFC 6979 candidates for P-256/SHA-256 (section 3.2)."""
    digest = _HASH(message).digest()
    x = _int2octets(secret)
    h1 = _bits2octets(digest)
    v = b"\x01" * _SCALAR_BYTES
    k = b"\x00" * _SCALAR_BYTES
    k = hmac.new(k, v + b"\x00" + x + h1, _HASH).digest()
    v = hmac.new(k, v, _HASH).digest()
    k = hmac.new(k, v + b"\x01" + x + h1, _HASH).digest()
    v = hmac.new(k, v, _HASH).digest()
    while True:
        t = b""
        while len(t) < _SCALAR_BYTES:
            v = hmac.new(k, v, _HASH).digest()
            t += v
        candidate = _bits2int(t)
        if 1 <= candidate < _N:
            yield candidate
        k = hmac.new(k, v + b"\x00", _HASH).digest()
        v = hmac.new(k, v, _HASH).digest()


def _sign_once(secret: int, message: bytes, nonce: int, low_s: bool) -> tuple[int, int] | None:
    z = _bits2int(_HASH(message).digest())
    point = _mul(nonce)
    if point is None:
        return None
    r = point[0] % _N
    if r == 0:
        return None
    s = _scalar_inv(nonce) * (z + r * secret) % _N
    if s == 0:
        return None
    if low_s and s > _N // 2:
        s = _N - s
    return r, s


def sign_digest(secret: int, message: bytes, *, low_s: bool = True) -> bytes:
    """Sign message (SHA-256) deterministically, returning 64-byte raw r||s."""
    if not isinstance(secret, int) or isinstance(secret, bool) or not 1 <= secret < _N:
        raise P256Error("P-256 private scalar must be an integer in [1, n-1]")
    for nonce in _rfc6979_nonces(secret, message):
        result = _sign_once(secret, message, nonce, low_s)
        if result is not None:
            return result[0].to_bytes(_SCALAR_BYTES, "big") + result[1].to_bytes(_SCALAR_BYTES, "big")
    raise AssertionError("unreachable")


def verify_digest(public_point: tuple[int, int], message: bytes, signature: bytes) -> bool:
    """Verify a 64-byte raw r||s SHA-256 ECDSA signature on P-256."""
    if not isinstance(signature, (bytes, bytearray)) or len(signature) != 2 * _SCALAR_BYTES:
        return False
    if not _on_curve(public_point):
        return False
    r = int.from_bytes(signature[:_SCALAR_BYTES], "big")
    s = int.from_bytes(signature[_SCALAR_BYTES:], "big")
    if not (1 <= r < _N and 1 <= s < _N):
        return False
    z = _bits2int(_HASH(message).digest())
    w = _scalar_inv(s)
    u1 = z * w % _N
    u2 = r * w % _N
    point = _add(_mul(u1), _mul(u2, public_point))
    return point is not None and point[0] % _N == r


def pem_encode(label: str, der: bytes) -> str:
    b64 = base64.b64encode(der).decode("ascii")
    body = "\n".join(b64[i:i + 64] for i in range(0, len(b64), 64))
    return "-----BEGIN " + label + "-----\n" + body + "\n-----END " + label + "-----\n"


_PEM_RE = re.compile(r"-----BEGIN ([A-Z0-9 ]+)-----\s*([A-Za-z0-9+/=\s]+?)\s*-----END \1-----")


def _decode_pem(text: str, labels: tuple[str, ...]) -> list[tuple[str, bytes]]:
    if not isinstance(text, str):
        raise P256Error("PEM input must be text")
    blocks: list[tuple[str, bytes]] = []
    for match in _PEM_RE.finditer(text.replace("\r\n", "\n").replace("\r", "\n")):
        label = match.group(1)
        if label not in labels:
            continue
        raw = re.sub(r"\s+", "", match.group(2))
        try:
            der = base64.b64decode(raw, validate=True)
        except Exception as exc:  # binascii.Error and ValueError
            raise P256Error("invalid base64 in PEM block") from exc
        blocks.append((label, der))
    return blocks


# --- Minimal DER reader/writer (definite lengths only) ----------------------

def _der_len(length: int) -> bytes:
    if length < 0x80:
        return bytes([length])
    encoded = length.to_bytes((length.bit_length() + 7) // 8, "big")
    return bytes([0x80 | len(encoded)]) + encoded


def _der(tag: int, content: bytes) -> bytes:
    return bytes([tag]) + _der_len(len(content)) + content


def _der_int(value: int) -> bytes:
    if value < 0:
        raise P256Error("negative DER integers are not used here")
    raw = value.to_bytes(max(1, (value.bit_length() + 7) // 8), "big")
    if raw[0] & 0x80:
        raw = b"\x00" + raw
    return _der(0x02, raw)


def _der_oid(encoded: bytes) -> bytes:
    return _der(0x06, encoded)


def _read_tlv(data: bytes, offset: int = 0) -> tuple[int, bytes, int]:
    if offset >= len(data):
        raise P256Error("truncated DER input")
    tag = data[offset]
    offset += 1
    if offset >= len(data):
        raise P256Error("truncated DER length")
    first = data[offset]
    offset += 1
    if first < 0x80:
        length = first
    elif first == 0x80:
        raise P256Error("indefinite-length DER is not supported")
    else:
        count = first & 0x7F
        if count > 4 or offset + count > len(data):
            raise P256Error("invalid or truncated DER length")
        length = int.from_bytes(data[offset:offset + count], "big")
        offset += count
        if length < 0x80:
            raise P256Error("non-minimal DER length")
    if offset + length > len(data):
        raise P256Error("truncated DER value")
    return tag, data[offset:offset + length], offset + length


def _children(content: bytes) -> list[tuple[int, bytes]]:
    items: list[tuple[int, bytes]] = []
    offset = 0
    while offset < len(content):
        tag, value, offset = _read_tlv(content, offset)
        items.append((tag, value))
    return items


def _parse_one(data: bytes) -> tuple[int, bytes]:
    tag, value, end = _read_tlv(data, 0)
    if end != len(data):
        raise P256Error("trailing bytes after DER value")
    return tag, value


def _expect(tag: int, value: bytes, wanted: int, what: str) -> bytes:
    if tag != wanted:
        raise P256Error(f"unexpected DER tag for {what}")
    return value


def _parse_algorithm_identifier(content: bytes) -> None:
    kids = _children(content)
    if len(kids) != 2 or kids[0][0] != 0x06 or kids[1][0] != 0x06:
        raise P256Error("unsupported EC algorithm identifier")
    if kids[0][1] != _OID_EC_PUBLIC_KEY or kids[1][1] != _OID_PRIME256V1:
        raise P256Error("only the P-256 curve (id-ecPublicKey/prime256v1) is supported")


def _point_from_uncompressed(raw: bytes) -> tuple[int, int]:
    if len(raw) != 65 or raw[0] != 0x04:
        raise P256Error("P-256 public key must be an uncompressed 65-byte point")
    point = (int.from_bytes(raw[1:33], "big"), int.from_bytes(raw[33:65], "big"))
    if not _on_curve(point):
        raise P256Error("public key point is not on P-256")
    return point


def _parse_spki_der(der: bytes) -> tuple[int, int]:
    tag, seq = _parse_one(der)
    _expect(tag, seq, 0x30, "SubjectPublicKeyInfo")
    kids = _children(seq)
    if len(kids) != 2 or kids[0][0] != 0x30 or kids[1][0] != 0x03:
        raise P256Error("malformed SubjectPublicKeyInfo")
    _parse_algorithm_identifier(kids[0][1])
    bits = kids[1][1]
    if len(bits) < 2 or bits[0] != 0x00:
        raise P256Error("malformed public key BIT STRING")
    return _point_from_uncompressed(bits[1:])


def _parse_sec1_private_der(der: bytes) -> int:
    tag, seq = _parse_one(der)
    _expect(tag, seq, 0x30, "ECPrivateKey")
    kids = _children(seq)
    if len(kids) < 2:
        raise P256Error("malformed ECPrivateKey")
    if kids[0] != (0x02, b"\x01"):
        raise P256Error("ECPrivateKey version must be 1")
    _expect(kids[1][0], kids[1][1], 0x04, "ECPrivateKey privateKey")
    raw = kids[1][1]
    if not 1 <= len(raw) <= _SCALAR_BYTES:
        raise P256Error("ECPrivateKey privateKey has an invalid length")
    secret = int.from_bytes(raw, "big")
    if not 1 <= secret < _N:
        raise P256Error("ECPrivateKey scalar is out of range")
    for tag, value in kids[2:]:
        if tag == 0xA0:
            inner_tag, inner = _parse_one(value)
            _expect(inner_tag, inner, 0x06, "ECPrivateKey parameters")
            if inner != _OID_PRIME256V1:
                raise P256Error("ECPrivateKey parameters are not P-256")
        elif tag == 0xA1:
            inner_tag, inner = _parse_one(value)
            _expect(inner_tag, inner, 0x03, "ECPrivateKey publicKey")
            if len(inner) < 2 or inner[0] != 0x00:
                raise P256Error("malformed ECPrivateKey publicKey")
            if _point_from_uncompressed(inner[1:]) != _mul(secret):
                raise P256Error("ECPrivateKey public key does not match its private scalar")
        else:
            raise P256Error("unexpected element in ECPrivateKey")
    return secret


def _parse_pkcs8_der(der: bytes) -> int:
    tag, seq = _parse_one(der)
    _expect(tag, seq, 0x30, "PrivateKeyInfo")
    kids = _children(seq)
    if len(kids) < 3 or kids[0][0] != 0x02 or kids[1][0] != 0x30 or kids[2][0] != 0x04:
        raise P256Error("malformed PKCS#8 PrivateKeyInfo")
    if kids[0][1] not in (b"\x00", b"\x01"):
        raise P256Error("unsupported PKCS#8 version")
    _parse_algorithm_identifier(kids[1][1])
    return _parse_sec1_private_der(kids[2][1])


def _private_scalar_from_der(der: bytes) -> int:
    errors: list[str] = []
    for parser in (_parse_pkcs8_der, _parse_sec1_private_der):
        try:
            return parser(der)
        except P256Error as exc:
            errors.append(str(exc))
    raise P256Error("not a supported P-256 private key DER: " + "; ".join(errors))


class PublicKey:
    """An immutable P-256 public key."""

    __slots__ = ("_point",)

    def __init__(self, x: int, y: int) -> None:
        point = (x, y)
        if not _on_curve(point):
            raise P256Error("public key point is not on P-256")
        self._point = point

    @property
    def x(self) -> int:
        return self._point[0]

    @property
    def y(self) -> int:
        return self._point[1]

    def __repr__(self) -> str:
        return f"PublicKey(x={self.x:#x}, y={self.y:#x})"

    def to_der(self) -> bytes:
        point = b"\x04" + self.x.to_bytes(32, "big") + self.y.to_bytes(32, "big")
        algorithm = _der(0x30, _der_oid(_OID_EC_PUBLIC_KEY) + _der_oid(_OID_PRIME256V1))
        return _der(0x30, algorithm + _der(0x03, b"\x00" + point))

    def to_pem(self) -> str:
        return pem_encode("PUBLIC KEY", self.to_der())

    def verify(self, message: bytes, signature: bytes) -> bool:
        return verify_digest(self._point, message, signature)

    @classmethod
    def from_der(cls, der: bytes) -> "PublicKey":
        point = _parse_spki_der(bytes(der))
        return cls(point[0], point[1])

    @classmethod
    def from_pem(cls, text: str) -> "PublicKey":
        blocks = _decode_pem(text, ("PUBLIC KEY",))
        if len(blocks) != 1:
            raise P256Error("expected exactly one PUBLIC KEY PEM block")
        point = _parse_spki_der(blocks[0][1])
        return cls(point[0], point[1])


class PrivateKey:
    """An immutable P-256 private key. repr() never exposes the scalar."""

    __slots__ = ("_secret",)

    def __init__(self, secret: int) -> None:
        if not isinstance(secret, int) or isinstance(secret, bool) or not 1 <= secret < _N:
            raise P256Error("P-256 private scalar must be an integer in [1, n-1]")
        self._secret = secret

    def __repr__(self) -> str:
        return "PrivateKey(<redacted>)"

    @property
    def public_key(self) -> PublicKey:
        point = _mul(self._secret)
        assert point is not None
        return PublicKey(point[0], point[1])

    def sign(self, message: bytes, *, low_s: bool = True) -> bytes:
        return sign_digest(self._secret, message, low_s=low_s)

    def to_der(self) -> bytes:
        """PKCS#8 PrivateKeyInfo DER for P-256 (includes the public key)."""
        pub = self.public_key
        public_point = b"\x04" + pub.x.to_bytes(32, "big") + pub.y.to_bytes(32, "big")
        sec1 = _der(
            0x30,
            _der_int(1)
            + _der(0x04, self._secret.to_bytes(32, "big"))
            + _der(0xA0, _der_oid(_OID_PRIME256V1))
            + _der(0xA1, _der(0x03, b"\x00" + public_point)),
        )
        algorithm = _der(0x30, _der_oid(_OID_EC_PUBLIC_KEY) + _der_oid(_OID_PRIME256V1))
        return _der(0x30, _der_int(0) + algorithm + _der(0x04, sec1))

    def to_pem(self) -> str:
        return pem_encode("PRIVATE KEY", self.to_der())


def generate_private_key() -> PrivateKey:
    """Create a fresh random P-256 private key using the OS CSPRNG."""
    return PrivateKey(secrets.randbelow(_N - 1) + 1)


def public_key_from_pem(text: str) -> PublicKey:
    return PublicKey.from_pem(text)


def load_public_key(data: str | bytes) -> PublicKey:
    """Load a P-256 SPKI public key from PEM text or raw DER bytes."""
    if isinstance(data, str):
        if "-----BEGIN" in data:
            return PublicKey.from_pem(data)
        try:
            der = bytes.fromhex(re.sub(r"\s+", "", data))
        except ValueError as exc:
            raise P256Error("public key is neither PEM nor hexadecimal DER") from exc
        return PublicKey.from_der(der)
    return PublicKey.from_der(data)


def load_private_key(data: str | bytes) -> PrivateKey:
    """Load a P-256 private key from PKCS#8/SEC1 PEM text or DER bytes."""
    if isinstance(data, str):
        if "-----BEGIN" in data:
            blocks = _decode_pem(data, ("PRIVATE KEY", "EC PRIVATE KEY"))
            if len(blocks) != 1:
                raise P256Error("expected exactly one P-256 private key PEM block")
            return PrivateKey(_private_scalar_from_der(blocks[0][1]))
        try:
            der = bytes.fromhex(re.sub(r"\s+", "", data))
        except ValueError as exc:
            raise P256Error("private key is neither PEM nor hexadecimal DER") from exc
        return PrivateKey(_private_scalar_from_der(der))
    return PrivateKey(_private_scalar_from_der(bytes(data)))


def spki_sha256(public_key: PublicKey) -> str:
    """SHA-256 fingerprint of the DER-encoded SubjectPublicKeyInfo."""
    return hashlib.sha256(public_key.to_der()).hexdigest()


def _selftest() -> None:
    # RFC 6979 appendix A.2.5 (ECDSA, P-256, SHA-256, message "sample").
    rfc_secret = 0xC9AFA9D845BA75166B5C215767B1D6934E50C3DB36E89B127B8A622B120F6721
    rfc_x = 0x60FED4BA255A9D31C961EB74C6356D68C049B8923B61FA6CE669622E60F29FB6
    rfc_y = 0x7903FE1008B8BC99A41AE9E95628BC64F2F1B20C2D7E9F5177A3C294D4462299
    rfc_r = 0xEFD48B2AACB6A8FD1140DD9CD45E81D69D2C877B56AAF991C34D0EA84EAF3716
    rfc_s = 0xF7CB1C942D657C41D436C7A1B6E29F65F3E900DBB9AFF4064DC4AB2F843ACDA8
    key = load_private_key(generate_private_key().to_pem())
    assert key.public_key.verify(b"probe", key.sign(b"probe"))
    assert not key.public_key.verify(b"probe", key.sign(b"other"))
    rfc_key = PrivateKey(rfc_secret)
    assert (rfc_key.public_key.x, rfc_key.public_key.y) == (rfc_x, rfc_y)
    deterministic = rfc_key.sign(b"sample", low_s=False)
    assert deterministic == rfc_r.to_bytes(32, "big") + rfc_s.to_bytes(32, "big")
    assert PrivateKey(_private_scalar_from_der(rfc_key.to_der()))._secret == rfc_secret
    assert PublicKey.from_pem(rfc_key.public_key.to_pem()).verify(b"sample", deterministic)
    print("p256 selftest: ok (RFC 6979 vector and round-trip)")


if __name__ == "__main__":
    _selftest()
