"""Deterministic tests for the generated upstream driver sources (no Go needed)."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import drivers  # noqa: E402


class GoModTests(unittest.TestCase):
    def test_points_replace_at_checkout_with_forward_slashes(self):
        text = drivers.go_mod("C:\\work\\tmp\\upstream\\tsubasa")
        self.assertIn("module tsubasa-interop-driver", text)
        self.assertIn("go 1.27.5", text)
        self.assertIn("require github.com/AFK-in-RL/tsubasa v0.0.0", text)
        self.assertIn("replace github.com/AFK-in-RL/tsubasa => C:/work/tmp/upstream/tsubasa", text)

    def test_accepts_posix_path(self):
        text = drivers.go_mod("/tmp/upstream/tsubasa")
        self.assertIn("replace github.com/AFK-in-RL/tsubasa => /tmp/upstream/tsubasa", text)


class DriverSourceTests(unittest.TestCase):
    def test_driver_names(self):
        self.assertEqual(
            set(drivers.DRIVER_SOURCES), {"interop-stream-client", "interop-relay-server"}
        )

    def test_stream_client_uses_latest_public_api(self):
        source = drivers.STREAM_CLIENT_GO
        for needle in (
            '"github.com/AFK-in-RL/tsubasa/relay"',
            "relay.Client",
            "StreamsAvailable()",
            "DatagramsAvailable()",
            "OpenStream(target)",
            "OpenUDP(target)",
            "Streams: true",
            "HANDSHAKE start_ms=",
            "INTEROP PASS",
            "RESULT mode=tcp",
            "RESULT mode=udp",
            'flag.Bool("udp"',
        ):
            self.assertIn(needle, source, needle)

    def test_relay_server_uses_latest_public_api_and_loopback_dial(self):
        source = drivers.RELAY_SERVER_GO
        for needle in (
            '"github.com/AFK-in-RL/tsubasa/relay"',
            "relay.NewServer(",
            "Streams: *streams",
            "Dial: func(ctx context.Context, network, addr string) (net.Conn, error)",
            "dialer.DialContext(ctx, network, addr)",
            "READY udp=%s streams=%v",
            "-streams",
            'flag.String("listen"',
        ):
            self.assertIn(needle, source, needle)

    def test_drivers_have_no_legacy_protocol_paths(self):
        for name, source in drivers.DRIVER_SOURCES.items():
            lowered = source.lower()
            for legacy in ("tsms", "tslv", "cap l3vpn", "capl3vpn"):
                self.assertNotIn(legacy, lowered, (name, legacy))

    def test_drivers_are_not_go_test_or_build_tagged_out(self):
        for source in drivers.DRIVER_SOURCES.values():
            self.assertIn("package main", source)
            self.assertIn("func main()", source)
            self.assertNotIn("//go:build", source)


if __name__ == "__main__":
    unittest.main()
