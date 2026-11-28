package com.ams.flink.cplm;

import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.JsonNode;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.ObjectMapper;
import org.apache.flink.shaded.jackson2.com.fasterxml.jackson.databind.node.ObjectNode;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.util.Arrays;
import java.util.List;

/**
 * Data-gap backfill, final review C (M2): a frozen output fixture. Since CHG-232 the live operators call the extracted
 * functions, so an operator-versus-function equality test compares the code with itself; a digest of the operator's
 * output, recorded once, pins the calculation itself. The digests were recorded from the code the Task 3.1 intermediate
 * run proved equal to the v2.10.0 operators ("Tests run: 4, Failures: 0" - old operators against the new functions).
 * The build-identity fields (commit, jar hash) name the build, not the calculation, and are left out.
 */
final class FrozenOutput {
    private static final ObjectMapper M = new ObjectMapper();
    private static final List<String> BUILD_IDENTITY = Arrays.asList("sourceCommit", "jarSha256", "source_commit", "jar_sha256");

    private FrozenOutput() {
    }

    /** SHA-256 (hex) over the JSON records in order, each without its build-identity fields. */
    static String digest(List<String> json) throws Exception {
        MessageDigest md = MessageDigest.getInstance("SHA-256");
        for (String j : json) {
            JsonNode n = M.readTree(j);
            strip(n);
            md.update(M.writeValueAsString(n).getBytes(StandardCharsets.UTF_8));
            md.update((byte) '\n');
        }
        StringBuilder sb = new StringBuilder();
        for (byte b : md.digest()) sb.append(String.format("%02x", b));
        return sb.toString();
    }

    private static void strip(JsonNode n) {
        if (n.isObject()) ((ObjectNode) n).remove(BUILD_IDENTITY);
        for (JsonNode child : n) strip(child);
    }
}
