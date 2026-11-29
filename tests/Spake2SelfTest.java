package io.github.muntashirakon.crypto.spake2;

import java.math.BigInteger;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Arrays;

public final class Spake2SelfTest {
    private static final BigInteger L = BigInteger.ONE.shiftLeft(252)
            .add(new BigInteger("27742317777372353535851937790883648493"));
    private static final byte[] ALICE_NAME = "adb pair client\0".getBytes(StandardCharsets.UTF_8);
    private static final byte[] BOB_NAME = "adb pair server\0".getBytes(StandardCharsets.UTF_8);

    private static void check(boolean ok, String label) {
        if (!ok) {
            throw new AssertionError("FAILED: " + label);
        }
        System.out.println("PASS " + label);
    }

    public static void main(String[] args) throws Exception {
        check(Spake2Context.isOnCurve(Spake2Context.BASE_B), "Base point B lies on Ed25519");
        check(Spake2Context.isOnCurve(Spake2Context.POINT_M), "Generator point M lies on Ed25519");
        check(Spake2Context.isOnCurve(Spake2Context.POINT_N), "Generator point N lies on Ed25519");

        String hexM = Spake2Context.toHex(Spake2Context.encodePoint(Spake2Context.POINT_M));
        String hexN = Spake2Context.toHex(Spake2Context.encodePoint(Spake2Context.POINT_N));
        check("5ada7e4bf6ddd9adb6626d32131c6b5c51a1e347a3478f53cfcf441b88eed12e".equals(hexM),
                "M encoding matches BoringSSL kM_str");
        check("10e3df0ae37d8e7a99b5fe74b44672103dbddcbd06af680d71329a11693bc778".equals(hexN),
                "N encoding matches BoringSSL kN_str");

        byte[] decM = Spake2Context.encodePoint(Spake2Context.decodePoint(Spake2Context.fromHex(hexM)));
        byte[] decN = Spake2Context.encodePoint(Spake2Context.decodePoint(Spake2Context.fromHex(hexN)));
        check(hexM.equals(Spake2Context.toHex(decM)) && hexN.equals(Spake2Context.toHex(decN)),
                "M and N decode/encode round-trip identically");

        byte[] orderTimesB = Spake2Context.encodePoint(Spake2Context.scalarMult(Spake2Context.BASE_B, L));
        byte[] idBytes = Spake2Context.encodePoint(Spake2Context.identity());
        check(Arrays.equals(orderTimesB, idBytes), "L * B equals group identity O");

        // 20 standard Alice <-> Bob handshakes using Android Wireless Debugging names.
        for (int i = 0; i < 20; i++) {
            byte[] pswd = ("123456-" + i).getBytes(StandardCharsets.UTF_8);
            Spake2Context alice = new Spake2Context(Spake2Role.Alice, ALICE_NAME, BOB_NAME);
            Spake2Context bob = new Spake2Context(Spake2Role.Bob, BOB_NAME, ALICE_NAME);
            byte[] aMsg = alice.generateMessage(pswd);
            byte[] bMsg = bob.generateMessage(pswd);
            check(aMsg.length == Spake2Context.MAX_MSG_SIZE && bMsg.length == Spake2Context.MAX_MSG_SIZE,
                    "Handshake " + i + " outputs 32-byte messages");
            check(Arrays.equals(aMsg, alice.getMyMsg()) && Arrays.equals(bMsg, bob.getMyMsg()),
                    "Handshake " + i + " getMyMsg matches generateMessage");
            byte[] aKey = alice.processMessage(bMsg);
            byte[] bKey = bob.processMessage(aMsg);
            check(aKey.length == Spake2Context.MAX_KEY_SIZE && Arrays.equals(aKey, bKey),
                    "Handshake " + i + " agrees on identical 64-byte key");
        }

        // OldAlice / OldBob compatibility with BoringSSL disable_password_scalar_hack permutations.
        for (int mode = 0; mode < 2; mode++) {
            byte[] pswd = "scalar-hack-compat".getBytes(StandardCharsets.UTF_8);
            Spake2Context alice = new Spake2Context(Spake2Role.Alice, ALICE_NAME, BOB_NAME);
            Spake2Context bob = new Spake2Context(Spake2Role.Bob, BOB_NAME, ALICE_NAME);
            if (mode == 0) alice.setDisablePasswordScalarHack(true);
            else bob.setDisablePasswordScalarHack(true);
            byte[] aMsg = alice.generateMessage(pswd);
            byte[] bMsg = bob.generateMessage(pswd);
            check(Arrays.equals(alice.processMessage(bMsg), bob.processMessage(aMsg)),
                    "BoringSSL scalar hack permutation mode " + mode + " cancels 8-torsion cleanly");
        }

        // Deterministic transcript verification against independent calculation.
        {
            byte[] pswd = "deterministic-spake2-vector".getBytes(StandardCharsets.UTF_8);
            BigInteger sa = BigInteger.valueOf(8L * 123456789L);
            BigInteger sb = BigInteger.valueOf(8L * 987654321L);
            Spake2Context alice = new Spake2Context(Spake2Role.Alice, ALICE_NAME, BOB_NAME);
            Spake2Context bob = new Spake2Context(Spake2Role.Bob, BOB_NAME, ALICE_NAME);
            byte[] aMsg = alice.generateMessageWithEphemeralScalar(pswd, sa);
            byte[] bMsg = bob.generateMessageWithEphemeralScalar(pswd, sb);
            byte[] k1 = alice.processMessage(bMsg);
            byte[] k2 = bob.processMessage(aMsg);
            check(Arrays.equals(k1, k2), "Deterministic BoringSSL vector matches across peers");

            // Expected shared DH point is sa * (sb * B) = (sa * sb) * B.
            byte[] expectedDh = Spake2Context.encodePoint(
                    Spake2Context.scalarMult(Spake2Context.BASE_B, sa.multiply(sb).mod(L)));
            byte[] pHash = MessageDigest.getInstance("SHA-512").digest(pswd);
            MessageDigest md = MessageDigest.getInstance("SHA-512");
            for (byte[] item : new byte[][] { ALICE_NAME, BOB_NAME, aMsg, bMsg, expectedDh, pHash }) {
                byte[] lenLe = new byte[8];
                long l = item.length;
                for (int j = 0; j < 8; j++) { lenLe[j] = (byte) (l & 0xff); l >>>= 8; }
                md.update(lenLe);
                md.update(item);
            }
            check(Arrays.equals(k1, md.digest()), "Transcript SHA-512 matches independent BoringSSL derivation");
        }

        // Wrong password mismatch.
        {
            Spake2Context alice = new Spake2Context(Spake2Role.Alice, ALICE_NAME, BOB_NAME);
            Spake2Context bob = new Spake2Context(Spake2Role.Bob, BOB_NAME, ALICE_NAME);
            byte[] aMsg = alice.generateMessage("password-one".getBytes(StandardCharsets.UTF_8));
            byte[] bMsg = bob.generateMessage("password-two".getBytes(StandardCharsets.UTF_8));
            check(!Arrays.equals(alice.processMessage(bMsg), bob.processMessage(aMsg)),
                    "Mismatched passwords produce distinct keys");
        }

        // Wrong identity mismatch.
        {
            byte[] pswd = "same-password".getBytes(StandardCharsets.UTF_8);
            Spake2Context alice = new Spake2Context(Spake2Role.Alice, ALICE_NAME, BOB_NAME);
            Spake2Context bob = new Spake2Context(Spake2Role.Bob, BOB_NAME, "wrong-client\0".getBytes(StandardCharsets.UTF_8));
            byte[] aMsg = alice.generateMessage(pswd);
            byte[] bMsg = bob.generateMessage(pswd);
            check(!Arrays.equals(alice.processMessage(bMsg), bob.processMessage(aMsg)),
                    "Mismatched peer identities produce distinct keys");
        }

        // Invalid point & non-canonical encoding rejection + Destroyable semantics.
        {
            Spake2Context alice = new Spake2Context(Spake2Role.Alice, ALICE_NAME, BOB_NAME);
            alice.generateMessage("test".getBytes(StandardCharsets.UTF_8));
            byte[] badNonCanonical = new byte[32];
            Arrays.fill(badNonCanonical, (byte) 0x7f);
            badNonCanonical[0] = (byte) 0xff;
            boolean rejected = false;
            try {
                alice.processMessage(badNonCanonical);
            } catch (IllegalStateException ex) {
                rejected = true;
            }
            check(rejected, "Invalid non-curve/non-canonical point throws IllegalStateException");
            alice.destroy();
            check(alice.isDestroyed(), "destroy() marks context destroyed");
            boolean reuseRejected = false;
            try {
                alice.processMessage(new byte[32]);
            } catch (IllegalStateException ex) {
                reuseRejected = true;
            }
            check(reuseRejected, "Destroyed context refuses processMessage");
        }

        System.out.println("SPAKE2_SELFTEST_ALL_PASSED");
    }
}
