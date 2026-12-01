package com.ams.sparkplug;

import org.junit.Test;
import org.slf4j.LoggerFactory;

import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

/**
 * CHG-248 (DEF-6): the edge node logs at INFO, with Kafka, tahu and jedis at WARN. Before, tahu-core's own
 * logback.xml (root TRACE) was the config, and Kafka's NetworkClient wrote a DEBUG line for every fetch.
 * On the test classpath target/classes (our src/main/resources/logback.xml) comes before the tahu-core jar.
 */
public class LoggingConfigTest {

    @Test
    public void kafkaNetworkClientIsNotAtDebug() {
        assertFalse(LoggerFactory.getLogger("org.apache.kafka.clients.NetworkClient").isDebugEnabled());
        assertFalse(LoggerFactory.getLogger("org.apache.kafka.clients.NetworkClient").isInfoEnabled());
    }

    @Test
    public void tahuAndJedisAreAtWarn() {
        assertFalse(LoggerFactory.getLogger("org.eclipse.tahu.message.SparkplugBPayloadEncoder").isInfoEnabled());
        assertFalse(LoggerFactory.getLogger("redis.clients.jedis.Connection").isInfoEnabled());
        assertTrue(LoggerFactory.getLogger("redis.clients.jedis.Connection").isWarnEnabled());
    }

    @Test
    public void ourOwnClassesLogAtInfoButNotDebug() {
        assertTrue(LoggerFactory.getLogger(AlarmMetricPublisher.class).isInfoEnabled());
        assertFalse(LoggerFactory.getLogger(AlarmMetricPublisher.class).isDebugEnabled());
        assertFalse(LoggerFactory.getLogger(AlarmMetricPublisher.class).isTraceEnabled());
    }
}
