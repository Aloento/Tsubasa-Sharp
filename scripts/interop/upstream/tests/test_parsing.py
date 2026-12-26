"""Deterministic tests for the pure parsing / capability assertions."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import parsing  # noqa: E402


class CapabilityMaskTests(unittest.TestCase):
    def test_latest_required_masks(self):
        self.assertEqual(parsing.ECHO_REQUIRED_CAPS, 0x8001)
        self.assertEqual(parsing.STREAMS_REQUIRED_CAPS, 0x8199)
        self.assertEqual(parsing.CAP_312, 0x8000)
        self.assertEqual(parsing.CAP_STREAM, 0x8)
        self.assertEqual(parsing.CAP_DATAGRAM, 0x10)
        self.assertEqual(parsing.CAP_310, 0x180)
        self.assertEqual(parsing.CAP_PQ, 0x1)

    def test_bit_indices_and_describe(self):
        self.assertEqual(parsing.bit_indices(0x8009), [0, 3, 15])
        self.assertEqual(parsing.bit_indices(0), [])
        self.assertEqual(parsing.describe_mask(0x8009), "CapPq|CapStream|Cap312")
        self.assertEqual(parsing.describe_mask(0), "none")
        self.assertEqual(parsing.describe_mask(1 << 34), "bit34")
        with self.assertRaises(ValueError):
            parsing.bit_indices(-1)

    def test_check_mask_accepts_latest_public_mask(self):
        self.assertEqual(parsing.check_mask(0x8009, parsing.ECHO_REQUIRED_CAPS), [])
        self.assertEqual(parsing.check_mask(0x8199, parsing.STREAMS_REQUIRED_CAPS), [])

    def test_check_mask_reports_missing_required_bits(self):
        problems = parsing.check_mask(0x1, parsing.STREAMS_REQUIRED_CAPS)
        joined = " | ".join(problems)
        self.assertIn("missing required CapStream", joined)
        self.assertIn("missing required Cap312", joined)
        self.assertIn("missing required Cap310.7", joined)
        self.assertEqual(len(problems), 5)

    def test_check_mask_rejects_private_and_reserved_bits(self):
        legacy = 0x8009 | (1 << 34)
        problems = parsing.check_mask(legacy, parsing.ECHO_REQUIRED_CAPS)
        self.assertTrue(any("private/obsolete capability bit 34" in p for p in problems))
        reserved = parsing.check_mask(0x8009 | (1 << 1))
        self.assertTrue(any("reserved or legacy capability bit 1" in p for p in reserved))

    def test_check_mask_accepts_all_public_bits(self):
        self.assertEqual(parsing.check_mask(0x91F9, 0), [])  # 0,3,4,5,6,7,8,12,15


class CapsLogParsingTests(unittest.TestCase):
    def test_parse_negotiated_single(self):
        line = "info: established session version=2 caps=0x8009 mode=default"
        self.assertEqual(parsing.parse_negotiated_caps(line), [0x8009])

    def test_parse_negotiated_multiple_and_ignores_other_fields(self):
        text = "established caps=0x8009\nmaxcaps=0x1\ncapabilities=0x800F\nretry caps=0x0001\n"
        self.assertEqual(parsing.parse_negotiated_caps(text), [0x8009, 0x1])
        self.assertEqual(parsing.parse_advertised_caps(text), [0x800F])

    def test_parse_no_caps(self):
        self.assertEqual(parsing.parse_negotiated_caps("tunnel up\n"), [])
        self.assertEqual(parsing.parse_advertised_caps("tunnel up\n"), [])

    def test_parse_requires_word_boundary_before_caps(self):
        self.assertEqual(parsing.parse_negotiated_caps("scaps=0x8009\ncaps=0x8001"), [0x8001])

    def test_assess_caps_requires_evidence_by_default(self):
        report = parsing.assess_caps("tunnel up, no capability line", parsing.ECHO_REQUIRED_CAPS)
        self.assertIn("no negotiated caps=0x... line in our CLI log", report.problems)
        relaxed = parsing.assess_caps("tunnel up", parsing.ECHO_REQUIRED_CAPS, require_evidence=False)
        self.assertEqual(relaxed.problems, ())

    def test_assess_caps_accepts_clean_log(self):
        text = "established caps=0x8199\nadvertised capabilities=0x8199\n"
        report = parsing.assess_caps(text, parsing.STREAMS_REQUIRED_CAPS)
        self.assertEqual(report.problems, ())
        self.assertEqual(report.negotiated, (0x8199,))
        self.assertEqual(report.advertised, (0x8199,))
        self.assertIn("Cap312", report.summary())
        self.assertEqual(report.as_dict()["negotiated"], ["0x8199"])

    def test_assess_caps_fails_on_missing_latest_bit(self):
        report = parsing.assess_caps("established caps=0x8009", parsing.STREAMS_REQUIRED_CAPS)
        self.assertTrue(any("missing required CapDatagram" in p for p in report.problems))

    def test_assess_caps_checks_every_negotiated_value(self):
        text = "established caps=0x8009\nreconnect caps=0x9\n"
        report = parsing.assess_caps(text, parsing.ECHO_REQUIRED_CAPS)
        self.assertEqual(len(report.negotiated), 2)
        self.assertTrue(any(p.startswith("negotiated caps 0x9: missing required Cap312") for p in report.problems))

    def test_assess_caps_fails_on_private_and_reserved_bits(self):
        text = "established caps=0x1F00008009\nadvertised capabilities=0x800B\n"
        report = parsing.assess_caps(text, parsing.ECHO_REQUIRED_CAPS)
        joined = " | ".join(report.problems)
        self.assertIn("private/obsolete capability bit 34", joined)
        self.assertIn("advertised capabilities 0x800b: reserved or legacy capability bit 1", joined)


class ServerSideEvidenceTests(unittest.TestCase):
    def test_advertised_capabilities_can_stand_in_for_negotiated(self):
        text = "ready listen=127.0.0.1:1 capabilities=0x8009 fec=off adaptive=on"
        report = parsing.assess_caps(
            text, parsing.ECHO_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        self.assertEqual(report.problems, ())
        self.assertEqual(report.advertised, (0x8009,))
        self.assertIn("Cap312", report.summary())

    def test_old_advertised_mask_still_fails_without_negotiated_line(self):
        text = "ready listen=127.0.0.1:1 capabilities=0x1 fec=off adaptive=on"
        report = parsing.assess_caps(
            text, parsing.ECHO_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        self.assertEqual(report.problems, ("advertised capabilities 0x1: missing required Cap312",))

    def test_no_evidence_fails_in_server_side_mode(self):
        report = parsing.assess_caps(
            "session established\n", parsing.ECHO_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        self.assertIn("no negotiated caps=0x... or advertised capabilities=0x... line", report.problems[0])

    def test_negotiated_line_wins_over_advertised_when_present(self):
        text = "ready capabilities=0x8009\nestablished caps=0x1\n"
        report = parsing.assess_caps(
            text, parsing.ECHO_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        self.assertTrue(any("negotiated caps 0x1: missing required Cap312" in p for p in report.problems))

    def test_advertised_private_bits_still_fail_in_server_side_mode(self):
        text = "ready capabilities=0x1F00008009\n"
        report = parsing.assess_caps(
            text, parsing.STREAMS_REQUIRED_CAPS, allow_advertised_without_negotiated=True
        )
        self.assertTrue(any("private/obsolete capability bit 34" in p for p in report.problems))

    def test_advertised_is_not_evidence_for_client_side_mode(self):
        text = "ready capabilities=0x8009\n"
        report = parsing.assess_caps(text, parsing.ECHO_REQUIRED_CAPS)
        self.assertEqual(report.problems, ("no negotiated caps=0x... line in our CLI log",))


class MarkerTests(unittest.TestCase):
    def test_missing_markers(self):
        text = "post-quantum exchange complete\n"
        self.assertEqual(parsing.missing_markers(text, ("post-quantum exchange complete", "tunnel up")), ["tunnel up"])
        self.assertEqual(parsing.missing_markers(text, ("post-quantum exchange complete",)), [])

    def test_present_markers_is_case_insensitive(self):
        self.assertEqual(parsing.present_markers("handshake used TSMS/1", ("tsms", "TSLV/1")), ["tsms"])
        self.assertEqual(parsing.present_markers("clean latest log", ("tsms", "tslv")), [])

    def test_require_any(self):
        self.assertTrue(parsing.require_any(" up for 1.2.3.4:1 ", (" ready", " up for ")))
        self.assertFalse(parsing.require_any("listening", (" ready", " up for ")))


if __name__ == "__main__":
    unittest.main()
