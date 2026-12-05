// reconnect (#1751): the reconnect contract the three SDKs share — what each close code decides, and scripted connection sequences with what the client
// reports. The .NET tests write it from a reviewed table; this core replays it through Client over the in-memory transport, running each backoff and
// handshake deadline to completion on the injected clock.

#include <memory>
#include <string>
#include <vector>

#include "client/client.hpp"
#include "fake_transport.hpp"
#include "golden_support.hpp"
#include "net/reconnect.hpp"
#include "test_framework.hpp"

using namespace typhon::client;
using namespace typhon::test;

namespace {

// Time runs in steps until the next attempt starts, or for this long: past any backoff of these short scenarios and the 5 s handshake deadline. It stops
// at the next attempt because this client's handshake deadline runs from the connect (restarting at the open), and the script opens the link only when
// its turn comes.
constexpr double RunOutMs = 60000;
constexpr double StepMs = 10;

Bytes KickBytes(std::uint32_t code)
{
    WireWriter w(256);
    WriteKick(w, {code, "scripted"});
    return {w.Written().begin(), w.Written().end()};
}

std::vector<std::string> Strings(const Value& array)
{
    std::vector<std::string> out;
    for (const auto& item : array.Items())
    {
        out.push_back(item.AsString());
    }

    return out;
}

// Runs a client against one scripted link per attempt and returns what it reported: "open" per session, "close N retry|stop" per attempt or session
// that ended. Client reports the close first and the give-up after it, so a close is a retry unless a give-up follows it.
std::vector<std::string> Replay(const Value& attempts)
{
    std::vector<std::shared_ptr<Link>> links;
    double now = 0;
    std::vector<std::string> events;
    std::size_t pendingClose = 0;
    // Checked after the polls, not in the callback: a CHECK thrown from inside a poll lands in the connection's own catch and is lost.
    bool giveUpFollowedItsClose = true;

    ClientOptions options;
    options.kind = "player";
    options.transport = [&]
    {
        links.push_back(std::make_shared<Link>());
        return std::make_unique<FakeTransport>(links.back());
    };
    options.now = [&] { return now; };
    options.random = [] { return 0.0; };
    options.onWelcome = [&](const SessionInfo&) { events.push_back("open"); };
    options.onClose = [&](const ConnectionClose& c)
    {
        events.push_back("close " + std::to_string(c.code) + " retry");
        pendingClose = events.size();
    };
    options.onGiveUp = [&](const ConnectionClose& c, ReconnectRule)
    {
        giveUpFollowedItsClose = giveUpFollowedItsClose && pendingClose == events.size();
        events.back() = "close " + std::to_string(c.code) + " stop";
    };
    Client client(std::move(options));

    auto pump = [&]
    {
        for (int i = 0; i < 64 && !links.empty() && !links.back()->incoming.empty(); i++)
        {
            client.Poll(0);
        }
    };

    client.Start();
    const auto& scripts = attempts.Items();
    for (std::size_t index = 0; index < scripts.size(); index++)
    {
        CHECK_MSG(links.size() == index + 1, "the client attempted the scripted connection");

        Link& link = *links.back();
        link.Open();
        for (const auto& action : Strings(scripts[index]))
        {
            const auto space = action.find(' ');
            const std::string verb = action.substr(0, space);
            const int code = space == std::string::npos ? 0 : std::stoi(action.substr(space + 1));
            if (verb == "welcome")
            {
                link.Deliver(Welcome());
            }
            else if (verb == "close")
            {
                link.ServerClose(code);
            }
            else if (verb == "kick")
            {
                link.Deliver(KickBytes(static_cast<std::uint32_t>(code)));
                link.ServerClose(CloseCode::Normal);
            }
            else if (verb == "kick-only")
            {
                link.Deliver(KickBytes(static_cast<std::uint32_t>(code)));
            }
            else
            {
                CHECK_MSG(verb == "silent", action.c_str());
            }
        }

        pump();
        for (double waited = 0; waited < RunOutMs && links.size() == index + 1; waited += StepMs)
        {
            now += StepMs;
            client.Poll(0);
        }
    }

    const std::string attemptsMade = "the client made " + std::to_string(links.size()) + " attempts for " + std::to_string(scripts.size()) + " scripted";
    CHECK_MSG(links.size() == scripts.size(), attemptsMade.c_str());
    CHECK_MSG(giveUpFollowedItsClose, "a give-up did not follow the close it decided");
    // What the client reported on its own; the Stop below closes the last session with BYE, which is the harness's doing.
    std::vector<std::string> reported = events;
    client.Stop();
    return reported;
}

}  // namespace

TEST(GoldenReconnect_EveryCloseCodeDecidesWhatTheVectorSays)
{
    const Value vector = GoldenJson("reconnect");
    for (const auto& entry : vector.Find("closeCodes")->Items())
    {
        const int code = static_cast<int>(entry.Find("code")->AsNumber());
        const std::string& rule = entry.Find("rule")->AsString();
        const ReconnectRule expected = rule == "reconnect" ? ReconnectRule::Reconnect : rule == "never" ? ReconnectRule::Never : ReconnectRule::Application;
        CHECK_MSG(rule == "reconnect" || rule == "never" || rule == "application", rule.c_str());
        CHECK_MSG(ReconnectRuleOf(code) == expected, code);
    }
}

TEST(GoldenReconnect_EveryScenarioReportsWhatTheVectorSays)
{
    // Every scenario runs and every mismatch is reported, as the TypeScript and .NET suites report each scenario on its own: a CHECK stops at the first.
    const Value vector = GoldenJson("reconnect");
    std::string failures;
    for (const auto& scenario : vector.Find("scenarios")->Items())
    {
        const std::string& name = scenario.Find("name")->AsString();
        const std::vector<std::string> expected = Strings(*scenario.Find("events"));
        std::vector<std::string> actual;
        try
        {
            actual = Replay(*scenario.Find("attempts"));
        }
        catch (const std::exception& e)
        {
            failures += "\n  " + name + ": " + e.what();
            continue;
        }

        if (actual != expected)
        {
            std::string got;
            for (const auto& e : actual)
            {
                got += (got.empty() ? "" : ", ") + e;
            }

            failures += "\n  " + name + " -> " + got;
        }
    }

    CHECK_MSG(failures.empty(), failures.c_str());
}
