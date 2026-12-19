package com.ams.flink.cplm;

import java.io.Serializable;

/**
 * CHG-261 (loop types Phase 1, design section 3): a loop's place in the confirmed control structures and its typed
 * registry links, as the registry publishes them on the per-loop metadata envelope - {@code cplm.loop.structure}
 * ({@code {"version":1,"normalMode":..,"memberships":[..]}}) and the {@code links} array of {@code cplm.loop.evidence}.
 * Parsed by {@link CplmLoopStructureParser}; carried on {@link CplmNormalizedSample#loopStructure}.
 *
 * Phase 1 carries it only: no gate, verdict, KPI or System Response reads it. It is not part of the loop profile, so no
 * profile hash (bundle_hash, method run ids) sees it.
 *
 * State: it rides samples held in keyed state (the Long job's rolling buffer, the Short job's buffer). Every class here
 * is a Flink POJO and the lists are arrays of POJOs, so Flink never falls back to Kryo for it and a later field can
 * be added the same way this one was (POJO schema evolution). The profile join shares one instance per loop between its
 * samples (Flink copies records between operators): never mutate one.
 */
public class CplmLoopStructure implements Serializable {
    private static final long serialVersionUID = 1L;

    /** The envelope parameter name (keyed {@code <loopId>:cplm.loop.structure} in the broadcast state). */
    public static final String ATTR = "cplm.loop.structure";

    /** The payload version this build reads. */
    public static final int VERSION = 1;

    public int version;
    /** The loop's declared normal mode: AUT / CAS / RCAS / MAN; null = today's rule. */
    public String normalMode;
    /**
     * CHG-420 (R02 15.2 / D10, item M5): the loop's required duty for its normal mode - ALWAYS or EXCEPT_MODES (then
     * {@link #dutyExceptModes} lists the approved modes); null = not declared: known mode time only, no compliance verdict.
     */
    public String requiredDuty;
    /** CHG-420: the approved exception modes of an EXCEPT_MODES duty (CENTUM words); null otherwise. */
    public String[] dutyExceptModes;
    /**
     * CHG-415 (R02 13 / 18, item L5): the loop's declared PV measurement kind - VOTED_2OO3 / MEDIAN_SELECTED / COMPENSATED; null
     * = DIRECT (one transmitter, the default) - and operation class - BATCH_RECIPE; null = CONTINUOUS. A declared value is not
     * calculated in this release: the checks that depend on it are NOT_SUPPORTED ({@link com.ams.flink.cplm.structure.SupportScope}).
     * POJO evolution: fields added after R02 D, older savepoints restore them null.
     */
    public String measurementKind;
    public String operationClass;
    /** Confirmed structures whose period covers the publish time; never null (may be empty). */
    public Membership[] memberships = new Membership[0];
    /** The registry's typed links (repair B2); never null (may be empty). The untyped {@code peers} list stays on configuredPeers. */
    public Link[] links = new Link[0];

    public CplmLoopStructure() {
    }

    /** No normal mode, no declared measurement kind or operation class, no membership and no link: the same as no structure. */
    public boolean isEmpty() {
        return normalMode == null && measurementKind == null && operationClass == null
                && (memberships == null || memberships.length == 0) && (links == null || links.length == 0);
    }

    /** One structure this loop belongs to. */
    public static class Membership implements Serializable {
        private static final long serialVersionUID = 1L;

        public String structureId;
        /** CASCADE / RATIO / SPLIT_RANGE / OVERRIDE / FEEDFORWARD. */
        public String kind;
        /** MASTER / SLAVE / RATIO_SLAVE / WILD_FLOW / VALVE_A / VALVE_B / CANDIDATE / FF_INPUT. */
        public String role;
        /** VALVE / VFD / SLAVE_SP; null = not declared. */
        public String outputDrives;
        /** The structure's valid-from (epoch ms); 0 = not given or unreadable. */
        public long validFromMs;
        /** The other members; never null (may be empty). */
        public Partner[] partners = new Partner[0];
        /**
         * CHG-268 (loop types Phase 2): the cascade's scales, filled by {@link CplmLoopStructureParser#of} from the members'
         * {@code cplm.loop.engineering} ranges - the slave's SP range is its PV range (CENTUM: master output range = slave SP
         * range), the master's and the slave's output ranges. The same on both members, so both windows compute the same pair
         * figures. Null = not declared (output ranges then 0-100 %, the link check NOT_RESOLVABLE). POJO evolution: fields
         * added after Phase 1, a Phase 1 savepoint restores them null.
         */
        public Double slaveSpLow, slaveSpHigh, masterOpLow, masterOpHigh, slaveOpLow, slaveOpHigh;
        /**
         * CHG-294 (loop types Phase 3, item 3.4): the cascade's newest model-based speed ratio, as cplm-api puts it on the
         * envelope ({@code speedRatio}) from the Response job's pair record: value (null = not resolvable), state GOOD /
         * ACCEPTABLE / POOR / NOT_RESOLVABLE, reason, when. All null until the cascade has a pair record. POJO evolution:
         * fields added after Phase 2, a Phase 2 (or v2.10.3) savepoint restores them null.
         */
        public Double speedRatio;
        public String speedRatioState, speedRatioReason;
        public Long speedRatioAtMs;
        /**
         * R02 M1 (CHG-394): the inner (slave) and outer (master) models' states behind that ratio (VALIDATED / CANDIDATE), as
         * cplm-api sends them ({@code speedRatio.innerModelState / outerModelState}); null = not sent (model quality UNKNOWN:
         * the ratio is then provisional). R02 L2 (CHG-398): a CASCADE's declared link transforms ({@code settings.linkBias},
         * slave SP engineering unit; {@code settings.linkRateLimit}, EU/s on the working SP); null = not declared (the
         * pending case: no transform). POJO evolution: fields added after Phase 6B, older savepoints restore them null.
         */
        public String speedRatioInnerModelState, speedRatioOuterModelState;
        public Double linkBias, linkRateLimit;
        /**
         * CHG-415 (R02 18): a CASCADE's declared number of levels ({@code settings.cascadeLevels}, 2..6); above 2 = a multi-stage
         * cascade, whose pair checks are not supported yet. Null = not declared (an ordinary pair). POJO evolution as above.
         */
        public Integer cascadeLevels;
        /**
         * CHG-359 (loop types Phase 5): the structure's settings as cplm-api puts them on a RATIO / SPLIT_RANGE / OVERRIDE /
         * FEEDFORWARD membership ({@code settings}; contracts/loop-roles/v1.json {@code settings}): the ratio and the "very low
         * wild flow" limit (engineering unit), the split points (controller output % where valve A / B is closed and fully
         * open) and the dead band, the override selector. {@code wildFlowLow/High} are filled by {@link CascadeScales#fill} from
         * the first WILD_FLOW member loop's PV range (a ratio's slave span uses {@code slaveSpLow/High}). All null on a cascade
         * and until a Phase 5 structure is confirmed. POJO evolution: fields added after Phase 3, older savepoints restore null.
         */
        public Double ratio, ratioLowWildFlow, aClosedAt, aOpenAt, bClosedAt, bOpenAt, splitDeadBand, wildFlowLow, wildFlowHigh;
        public String selector;
        /**
         * R02 (CHG-400..409): the optional settings the plant supplies later (R02 section 21, D05-D07). Ratio: bias (controlled-flow
         * unit), basis MASS / VOLUME / MOLAR, conversion factor or the two densities, the declared working-SP limits, the
         * reverse-flow policy EXCLUDE / ALLOW. Split range: per-valve availability (false = bypassed), the valve the controller's own
         * VP measures (null = not confirmed: that VP is not used), and a list of valves for more than two. All null when not
         * declared; POJO evolution: fields added after Phase 5, older savepoints restore them null.
         */
        public Double ratioBias, ratioConversion, wildDensity, controlledDensity, ratioSpLow, ratioSpHigh;
        public String ratioBasis, reverseFlow, vpBranch;
        public Boolean aAvailable, bAvailable;
        public Branch[] branches;

        public Membership() {
        }
    }

    /** R02 (CHG-404): one valve of a split range declared as a list: where it is closed and fully open (controller output %). */
    public static class Branch implements Serializable {
        private static final long serialVersionUID = 1L;

        public String name;
        public Double closedAt, openAt;
        /** null = not declared (available). */
        public Boolean available;

        public Branch() {
        }
    }

    /** Another member of the same structure. */
    public static class Partner implements Serializable {
        private static final long serialVersionUID = 1L;

        public String loopId;
        public String role;

        public Partner() {
        }
    }

    /** One registry link of this loop, typed (PEER / UPSTREAM_OF / ...), OUT = this loop is its from-end. */
    public static class Link implements Serializable {
        private static final long serialVersionUID = 1L;

        public String loopId;
        public String relType;
        /** OUT or IN. */
        public String direction;

        public Link() {
        }
    }
}
