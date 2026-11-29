package io.github.muntashirakon.crypto.spake2;

import java.math.BigInteger;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.security.SecureRandom;
import java.util.Arrays;
import java.util.Objects;
import javax.security.auth.Destroyable;

/**
 * Clean-room pure-Java SPAKE2 implementation over Edwards25519 compatible with
 * BoringSSL's {@code spake25519} protocol and Android Wireless Debugging ({@code libadb-android}).
 */
public class Spake2Context implements Destroyable {
    public static final int MAX_MSG_SIZE = 32;
    public static final int MAX_KEY_SIZE = 64;

    private static final BigInteger P = BigInteger.ONE.shiftLeft(255).subtract(BigInteger.valueOf(19));
    private static final BigInteger L = BigInteger.ONE.shiftLeft(252)
            .add(new BigInteger("27742317777372353535851937790883648493"));
    private static final BigInteger D = BigInteger.valueOf(-121665)
            .multiply(BigInteger.valueOf(121666).modInverse(P)).mod(P);
    private static final BigInteger TWO_D = D.shiftLeft(1).mod(P);
    private static final BigInteger SQRT_MINUS_ONE = BigInteger.valueOf(2)
            .modPow(P.subtract(BigInteger.ONE).shiftRight(2), P);
    private static final BigInteger EXP_P_MINUS_5_DIV_8 = P.subtract(BigInteger.valueOf(5)).shiftRight(3);

    private static final Point IDENTITY = new Point(BigInteger.ZERO, BigInteger.ONE, BigInteger.ONE, BigInteger.ZERO);

    // RFC 8032 Ed25519 base point B: y = 4/5 mod p, even x.
    static final Point BASE_B = decodeCanonicalChecked(
            "5866666666666666666666666666666666666666666666666666666666666666");

    // BoringSSL spake25519 generator points M and N.
    static final Point POINT_M = fromAffine(
            new BigInteger("31406539342727633121250288103050113562375374900226415211311216773867585644232"),
            new BigInteger("21177308356423958466833845032658859666296341766942662650232962324899758529114"));
    static final Point POINT_N = fromAffine(
            new BigInteger("49918732221787544735331783592030787422991506689877079631459872391322455579424"),
            new BigInteger("54629554431565467720832445949441049581317094546788069926228343916274969994000"));

    private static final SecureRandom RNG = new SecureRandom();

    private enum State {
        INIT,
        MSG_GENERATED,
        KEY_GENERATED
    }

    static final class Point {
        final BigInteger x;
        final BigInteger y;
        final BigInteger z;
        final BigInteger t;

        Point(BigInteger x, BigInteger y, BigInteger z, BigInteger t) {
            this.x = x;
            this.y = y;
            this.z = z;
            this.t = t;
        }
    }

    private final Spake2Role myRole;
    private final byte[] myName;
    private final byte[] theirName;
    private final byte[] myMsg = new byte[MAX_MSG_SIZE];
    private final byte[] passwordHash = new byte[MAX_KEY_SIZE];

    private BigInteger privateScalar = BigInteger.ZERO;
    private BigInteger passwordScalar = BigInteger.ZERO;
    private boolean disablePasswordScalarHack = false;
    private State state = State.INIT;
    private boolean destroyed = false;

    public Spake2Context(Spake2Role myRole, byte[] myName, byte[] theirName) {
        this.myRole = Objects.requireNonNull(myRole, "myRole");
        this.myName = myName == null ? new byte[0] : Arrays.copyOf(myName, myName.length);
        this.theirName = theirName == null ? new byte[0] : Arrays.copyOf(theirName, theirName.length);
    }

    public byte[] getMyMsg() {
        return Arrays.copyOf(myMsg, myMsg.length);
    }

    public boolean isDisablePasswordScalarHack() {
        return disablePasswordScalarHack;
    }

    public void setDisablePasswordScalarHack(boolean disablePasswordScalarHack) {
        if (destroyed || state != State.INIT) {
            throw new IllegalStateException("Context is no longer in initial state.");
        }
        this.disablePasswordScalarHack = disablePasswordScalarHack;
    }

    public byte[] generateMessage(byte[] password) {
        if (destroyed) {
            throw new IllegalStateException("Context has been destroyed.");
        }
        if (state != State.INIT) {
            throw new IllegalStateException("Message has already been generated.");
        }
        Objects.requireNonNull(password, "password");

        byte[] rand64 = new byte[64];
        RNG.nextBytes(rand64);
        try {
            // Multiply by cofactor 8 to clear small-order components on peer's point.
            BigInteger scalar = reduceLittleEndian64(rand64).shiftLeft(3);
            return generateMessageWithEphemeralScalar(password, scalar);
        } finally {
            Arrays.fill(rand64, (byte) 0);
        }
    }

    byte[] generateMessageWithEphemeralScalar(byte[] password, BigInteger ephemeralScalarMultipleOf8) {
        if (destroyed || state != State.INIT) {
            throw new IllegalStateException("Invalid context state.");
        }
        this.privateScalar = ephemeralScalarMultipleOf8;

        byte[] digest = sha512(password);
        System.arraycopy(digest, 0, this.passwordHash, 0, MAX_KEY_SIZE);
        Arrays.fill(digest, (byte) 0);

        BigInteger w = reduceLittleEndian64(this.passwordHash);
        if (!disablePasswordScalarHack) {
            // Match BoringSSL spake25519 scalar hack: add odd-multiple shifts of L so (w & 7) == 0.
            if (w.testBit(0)) {
                w = w.add(L);
            }
            if (w.testBit(1)) {
                w = w.add(L.shiftLeft(1));
            }
            if (w.testBit(2)) {
                w = w.add(L.shiftLeft(2));
            }
        }
        this.passwordScalar = w;

        Point pPoint = scalarMult(BASE_B, this.privateScalar);
        Point mask = scalarMult(myRole == Spake2Role.Alice ? POINT_M : POINT_N, this.passwordScalar);
        Point pStar = add(pPoint, mask);
        byte[] encoded = encodePoint(pStar);
        System.arraycopy(encoded, 0, this.myMsg, 0, MAX_MSG_SIZE);
        this.state = State.MSG_GENERATED;
        return Arrays.copyOf(this.myMsg, MAX_MSG_SIZE);
    }

    public byte[] processMessage(byte[] theirMsg) {
        if (destroyed) {
            throw new IllegalStateException("Context has been destroyed.");
        }
        if (state != State.MSG_GENERATED) {
            throw new IllegalStateException("Context is not ready to process peer message.");
        }
        if (theirMsg == null || theirMsg.length != MAX_MSG_SIZE) {
            throw new IllegalStateException("Peer message must be 32 bytes.");
        }

        Point qStar = decodePoint(theirMsg);
        if (qStar == null) {
            throw new IllegalStateException("Peer message is not a valid Edwards25519 point.");
        }

        Point peersMask = scalarMult(myRole == Spake2Role.Alice ? POINT_N : POINT_M, this.passwordScalar);
        Point qPoint = add(qStar, negate(peersMask));
        Point dhShared = scalarMult(qPoint, this.privateScalar);
        byte[] dhEncoded = encodePoint(dhShared);

        try {
            MessageDigest md = sha512Digest();
            if (myRole == Spake2Role.Alice) {
                updateWithLengthPrefix(md, myName);
                updateWithLengthPrefix(md, theirName);
                updateWithLengthPrefix(md, myMsg);
                updateWithLengthPrefix(md, theirMsg);
            } else {
                updateWithLengthPrefix(md, theirName);
                updateWithLengthPrefix(md, myName);
                updateWithLengthPrefix(md, theirMsg);
                updateWithLengthPrefix(md, myMsg);
            }
            updateWithLengthPrefix(md, dhEncoded);
            updateWithLengthPrefix(md, passwordHash);

            byte[] outKey = md.digest();
            this.state = State.KEY_GENERATED;
            return outKey;
        } finally {
            Arrays.fill(dhEncoded, (byte) 0);
        }
    }

    @Override
    public boolean isDestroyed() {
        return destroyed;
    }

    @Override
    public void destroy() {
        if (!destroyed) {
            destroyed = true;
            Arrays.fill(myMsg, (byte) 0);
            Arrays.fill(passwordHash, (byte) 0);
            privateScalar = BigInteger.ZERO;
            passwordScalar = BigInteger.ZERO;
        }
    }

    static Point fromAffine(BigInteger x, BigInteger y) {
        BigInteger nx = x.mod(P);
        BigInteger ny = y.mod(P);
        return new Point(nx, ny, BigInteger.ONE, nx.multiply(ny).mod(P));
    }

    static Point identity() {
        return IDENTITY;
    }

    static boolean isOnCurve(Point pt) {
        if (pt.z.signum() == 0) {
            return false;
        }
        BigInteger zInv = pt.z.modInverse(P);
        BigInteger x = pt.x.multiply(zInv).mod(P);
        BigInteger y = pt.y.multiply(zInv).mod(P);
        BigInteger x2 = x.multiply(x).mod(P);
        BigInteger y2 = y.multiply(y).mod(P);
        BigInteger lhs = y2.subtract(x2).mod(P);
        BigInteger rhs = BigInteger.ONE.add(D.multiply(x2).mod(P).multiply(y2)).mod(P);
        return lhs.equals(rhs);
    }

    static Point negate(Point pt) {
        return new Point(P.subtract(pt.x).mod(P), pt.y, pt.z, P.subtract(pt.t).mod(P));
    }

    // Complete twisted Edwards extended-coordinate addition (valid for doubling and identity on a = -1).
    static Point add(Point p1, Point p2) {
        BigInteger a = p1.y.subtract(p1.x).multiply(p2.y.subtract(p2.x)).mod(P);
        BigInteger b = p1.y.add(p1.x).multiply(p2.y.add(p2.x)).mod(P);
        BigInteger c = TWO_D.multiply(p1.t).mod(P).multiply(p2.t).mod(P);
        BigInteger d = p1.z.multiply(p2.z).shiftLeft(1).mod(P);
        BigInteger e = b.subtract(a).mod(P);
        BigInteger f = d.subtract(c).mod(P);
        BigInteger g = d.add(c).mod(P);
        BigInteger h = b.add(a).mod(P);
        return new Point(
                e.multiply(f).mod(P),
                g.multiply(h).mod(P),
                f.multiply(g).mod(P),
                e.multiply(h).mod(P));
    }

    static Point scalarMult(Point pt, BigInteger scalar) {
        Point r0 = IDENTITY;
        Point r1 = pt;
        for (int bit = 255; bit >= 0; bit--) {
            if (scalar.testBit(bit)) {
                r0 = add(r0, r1);
                r1 = add(r1, r1);
            } else {
                r1 = add(r0, r1);
                r0 = add(r0, r0);
            }
        }
        return r0;
    }

    static byte[] encodePoint(Point pt) {
        BigInteger zInv = pt.z.modInverse(P);
        BigInteger x = pt.x.multiply(zInv).mod(P);
        BigInteger y = pt.y.multiply(zInv).mod(P);
        byte[] out = toLittleEndian32(y);
        if (x.testBit(0)) {
            out[31] |= (byte) 0x80;
        }
        return out;
    }

    static Point decodePoint(byte[] encoded) {
        if (encoded == null || encoded.length != 32) {
            return null;
        }
        byte[] yBytes = Arrays.copyOf(encoded, 32);
        int xSign = (yBytes[31] >> 7) & 1;
        yBytes[31] &= 0x7f;

        BigInteger y = fromLittleEndianUnsigned(yBytes);
        if (y.compareTo(P) >= 0) {
            return null;
        }

        BigInteger y2 = y.multiply(y).mod(P);
        BigInteger u = y2.subtract(BigInteger.ONE).mod(P);
        BigInteger v = D.multiply(y2).add(BigInteger.ONE).mod(P);
        BigInteger v3 = v.multiply(v).mod(P).multiply(v).mod(P);
        BigInteger v7 = v3.multiply(v3).mod(P).multiply(v).mod(P);
        BigInteger beta = u.multiply(v3).mod(P).multiply(u.multiply(v7).mod(P).modPow(EXP_P_MINUS_5_DIV_8, P)).mod(P);

        BigInteger check = v.multiply(beta).mod(P).multiply(beta).mod(P);
        BigInteger x;
        if (check.equals(u)) {
            x = beta;
        } else if (check.equals(P.subtract(u).mod(P))) {
            x = beta.multiply(SQRT_MINUS_ONE).mod(P);
        } else {
            return null;
        }

        if (x.signum() == 0 && xSign == 1) {
            return null;
        }
        if ((x.testBit(0) ? 1 : 0) != xSign) {
            x = P.subtract(x);
        }

        Point pt = fromAffine(x, y);
        return isOnCurve(pt) ? pt : null;
    }

    private static Point decodeCanonicalChecked(String hex) {
        Point pt = decodePoint(fromHex(hex));
        if (pt == null) {
            throw new AssertionError("Invalid built-in Ed25519 constant point.");
        }
        return pt;
    }

    private static BigInteger reduceLittleEndian64(byte[] bytes64) {
        return fromLittleEndianUnsigned(bytes64).mod(L);
    }

    private static BigInteger fromLittleEndianUnsigned(byte[] le) {
        byte[] be = new byte[le.length + 1];
        for (int i = 0; i < le.length; i++) {
            be[le.length - i] = le[i];
        }
        return new BigInteger(1, be);
    }

    private static byte[] toLittleEndian32(BigInteger value) {
        byte[] be = value.toByteArray();
        byte[] out = new byte[32];
        int srcPos = Math.max(0, be.length - 32);
        int len = Math.min(32, be.length);
        for (int i = 0; i < len; i++) {
            out[i] = be[be.length - 1 - i];
        }
        if (srcPos > 0 && be[0] != 0) {
            throw new IllegalArgumentException("Scalar/coordinate exceeds 256 bits.");
        }
        return out;
    }

    private static void updateWithLengthPrefix(MessageDigest md, byte[] data) {
        byte[] lenLe = new byte[8];
        long len = data.length;
        for (int i = 0; i < 8; i++) {
            lenLe[i] = (byte) (len & 0xffL);
            len >>>= 8;
        }
        md.update(lenLe);
        md.update(data);
    }

    private static MessageDigest sha512Digest() {
        try {
            return MessageDigest.getInstance("SHA-512");
        } catch (NoSuchAlgorithmException e) {
            throw new IllegalStateException("SHA-512 unavailable", e);
        }
    }

    private static byte[] sha512(byte[] input) {
        return sha512Digest().digest(input);
    }

    static byte[] fromHex(String hex) {
        int len = hex.length();
        byte[] out = new byte[len / 2];
        for (int i = 0; i < out.length; i++) {
            int hi = Character.digit(hex.charAt(2 * i), 16);
            int lo = Character.digit(hex.charAt(2 * i + 1), 16);
            out[i] = (byte) ((hi << 4) | lo);
        }
        return out;
    }

    static String toHex(byte[] bytes) {
        StringBuilder sb = new StringBuilder(bytes.length * 2);
        for (byte b : bytes) {
            sb.append(Character.forDigit((b >>> 4) & 0xf, 16));
            sb.append(Character.forDigit(b & 0xf, 16));
        }
        return sb.toString();
    }
}
