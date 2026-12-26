"""Deterministic tests for our-side CLI command construction."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import cli_contract  # noqa: E402
from cli_contract import CliContractError, RoleStatus  # noqa: E402


class SupportedRoleCommandTests(unittest.TestCase):
    def test_udp_server_command(self):
        argv = cli_contract.argv_for(
            "udp-server", listen="127.0.0.1:9000", upstream="127.0.0.1:9001", password="pw"
        )
        self.assertEqual(
            argv,
            ["server", "--listen", "127.0.0.1:9000", "--upstream", "127.0.0.1:9001",
             "--password", "pw", "--pq", "require"],
        )

    def test_udp_client_command(self):
        argv = cli_contract.argv_for("udp-client", listen="127.0.0.1:9002", server="127.0.0.1:9000", password="pw")
        self.assertEqual(
            argv,
            ["client", "--listen", "127.0.0.1:9002", "--server", "127.0.0.1:9000",
             "--password", "pw", "--pq", "require"],
        )

    def test_client_obfs_appends_obfs(self):
        argv = cli_contract.argv_for("client-obfs", listen="127.0.0.1:9002", server="127.0.0.1:9000", password="pw")
        self.assertEqual(argv[-1], "--obfs")
        self.assertEqual(argv[:5], ["client", "--listen", "127.0.0.1:9002", "--server", "127.0.0.1:9000"])

    def test_unused_placeholders_do_not_matter(self):
        argv = cli_contract.argv_for(
            "udp-client", listen="l", server="s", password="p", look_name="example.com",
            tun_addr="10.9.0.2/24", routes="10.9.0.1/32",
        )
        self.assertNotIn("look_name", argv)
        self.assertNotIn("10.9.0.2/24", argv)

    def test_missing_placeholder_is_a_contract_error(self):
        with self.assertRaises(CliContractError) as ctx:
            cli_contract.argv_for("udp-server", listen="127.0.0.1:1")
        self.assertIn("missing placeholder", str(ctx.exception))
        self.assertIs(ctx.exception.status, RoleStatus.SUPPORTED)


class BlockedRoleTests(unittest.TestCase):
    def test_vpn_roles_are_missing_not_skipped(self):
        for role in ("vpn-client", "vpn-gateway"):
            spec = cli_contract.ROLES[role]
            self.assertIs(spec.status, RoleStatus.MISSING)
            self.assertEqual(spec.argv, ())
            reason = cli_contract.unavailable_reason(role)
            self.assertTrue(reason.startswith("missing-feature [" + role + "]"), reason)
            with self.assertRaises(CliContractError) as ctx:
                cli_contract.argv_for(role)
            self.assertIn("missing-feature", str(ctx.exception))
            # even provisional attempts stay blocked for missing roles
            self.assertIsNotNone(cli_contract.unavailable_reason(role, allow_provisional=True))

    def test_streams_client_is_awaiting_contract(self):
        blockers = cli_contract.role_blockers(("streams-client",))
        self.assertEqual(len(blockers), 1)
        self.assertTrue(blockers[0].startswith("awaiting-contract [streams-client]"), blockers[0])
        self.assertIn("legacy TSMS/1", blockers[0])

    def test_streams_server_is_supported(self):
        self.assertEqual(cli_contract.role_blockers(("streams-server",)), [])
        self.assertIsNone(cli_contract.unavailable_reason("streams-server"))
        self.assertIs(cli_contract.ROLES["streams-server"].status, RoleStatus.SUPPORTED)

    def test_awaiting_contract_can_be_attempted_provisionally(self):
        for role in ("client-look", "streams-client", "faketcp-client", "faketcp-server"):
            self.assertIsNone(cli_contract.unavailable_reason(role, allow_provisional=True), role)
            self.assertIsNotNone(cli_contract.unavailable_reason(role, allow_provisional=False), role)

    def test_streams_server_argv(self):
        argv = cli_contract.argv_for("streams-server", listen="127.0.0.1:9000", password="pw")
        self.assertEqual(
            argv, ["relay", "--listen", "127.0.0.1:9000", "--password", "pw", "--carrier", "udp", "--pq", "require"]
        )

    def test_streams_client_provisional_argv(self):
        argv = cli_contract.argv_for(
            "streams-client", allow_provisional=True, listen="127.0.0.1:1080", server="127.0.0.1:9000", password="pw"
        )
        self.assertEqual(
            argv,
            ["socks5", "--listen", "127.0.0.1:1080", "--server", "127.0.0.1:9000", "--password", "pw",
             "--protocol", "socks5", "--pq", "require"],
        )

    def test_faketcp_provisional_argv_carries_transport(self):
        argv = cli_contract.argv_for(
            "faketcp-client", allow_provisional=True, listen="127.0.0.1:9002",
            server="[::1]:9000", password="pw",
        )
        self.assertEqual(argv[-2:], ["--transport", "faketcp"])
        self.assertIn("[::1]:9000", argv)

    def test_client_look_provisional_argv(self):
        argv = cli_contract.argv_for(
            "client-look", allow_provisional=True, listen="127.0.0.1:9002",
            server="127.0.0.1:9000", password="pw", look_name="cloudflare.com",
        )
        self.assertEqual(argv[-4:], ["--look", "quic", "--look-name", "cloudflare.com"])

    def test_unknown_role(self):
        with self.assertRaises(CliContractError):
            cli_contract.argv_for("does-not-exist")
        with self.assertRaises(CliContractError):
            cli_contract.unavailable_reason("does-not-exist")


class OptionPreflightTests(unittest.TestCase):
    def test_required_options_deduplicated_and_ordered(self):
        self.assertEqual(cli_contract.required_options("udp-server"), ["--listen", "--upstream", "--password", "--pq"])
        self.assertEqual(
            cli_contract.required_options("client-look"),
            ["--listen", "--server", "--password", "--pq", "--look", "--look-name"],
        )
        self.assertEqual(cli_contract.required_options("vpn-client"), [])

    def test_unlisted_options_finds_wrong_contract(self):
        help_text = "Usage: client --listen HOST:PORT --server HOST:PORT --password PW --pq require"
        self.assertEqual(cli_contract.unlisted_options("udp-client", help_text), [])
        self.assertEqual(cli_contract.unlisted_options("client-look", help_text), ["--look", "--look-name"])

    def test_every_role_option_is_long_form(self):
        for role in cli_contract.ROLES:
            for option in cli_contract.required_options(role):
                self.assertTrue(option.startswith("--"), (role, option))


class RoleTableTests(unittest.TestCase):
    def test_roles_are_self_consistent(self):
        for role, spec in cli_contract.ROLES.items():
            self.assertEqual(spec.role, role)
            self.assertTrue(spec.feature, role)
            if spec.status is RoleStatus.SUPPORTED:
                self.assertTrue(spec.argv)
                self.assertIsNotNone(spec.command)
            elif spec.status is RoleStatus.AWAITING_CONTRACT:
                self.assertTrue(spec.reason, role)
                self.assertTrue(spec.argv, role)
                self.assertIsNotNone(spec.command)
            else:
                self.assertTrue(spec.reason, role)
                self.assertEqual(spec.argv, (), role)
                self.assertIsNone(spec.command)

    def test_table_rows_matches_roles(self):
        rows = cli_contract.table_rows()
        self.assertEqual([row["role"] for row in rows], list(cli_contract.ROLES))
        statuses = {row["role"]: row["status"] for row in rows}
        self.assertEqual(statuses["udp-server"], "supported")
        self.assertEqual(statuses["streams-server"], "supported")
        self.assertEqual(statuses["streams-client"], "awaiting-contract")
        self.assertEqual(statuses["vpn-gateway"], "missing")

    def test_role_blockers_order_preserved(self):
        blockers = cli_contract.role_blockers(("udp-server", "vpn-client", "client-look"))
        self.assertEqual(len(blockers), 2)
        self.assertIn("[vpn-client]", blockers[0])
        self.assertIn("[client-look]", blockers[1])
        self.assertEqual(cli_contract.role_blockers(("udp-server", "udp-client")), [])


if __name__ == "__main__":
    unittest.main()
