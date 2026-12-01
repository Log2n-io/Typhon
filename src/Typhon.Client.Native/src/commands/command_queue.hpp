#pragma once

#include <cstdint>
#include <functional>
#include <memory>
#include <span>
#include <vector>

#include "catalog/catalog_plan.hpp"
#include "store/memory.hpp"
#include "wire/commands.hpp"
#include "wire/field_codec.hpp"
#include "wire/writer.hpp"

namespace typhon::client {

class RealmFrame;

// What CommandQueue::Enqueue returns instead of a sequence number.
inline constexpr std::int32_t CommandRateLimited = -1;
// MaxUnsettledCommands commands are already unsettled - queued or sent, not yet covered by SELF.lastSeq (CommandQueue::Settle). -2 here and in TypeScript;
// -3 in .NET, whose -2 is NotConnected. Seqs are u16 compared
// with serial arithmetic, which breaks at 2^15 outstanding; a held server's lastSeq is frozen while a client keeps sending (17-tick-control), so the
// queue stops well short of it. The command is not queued and spends no rate.
inline constexpr std::int32_t CommandUnsettled = -2;
// The most commands a CommandQueue keeps unsettled: 2^14, half of what serial arithmetic on a u16 seq allows.
inline constexpr std::uint32_t MaxUnsettledCommands = 1u << 14;

// Batches a rendered frame's commands into COMMANDS messages (§ 3) — the TypeScript SDK's commands/queue.ts:
// - Seq: u16, wrapping, one space across every command type; SELF.lastSeq reports the highest drained (W31).
// - Latest wins: a `latest` command replaces the pending one of its type, with a fresh seq.
// - The cap: a batch is split into as many messages as limits.clientMessageBytes needs, all with the same clientTick; a single command
//   above the cap is a caller error.
// - The rate: a token bucket per type from the catalog's rate, a pre-check only — the server's bucket decides.
// - The window: at most MaxUnsettledCommands seqs past the newest SELF.lastSeq given to Settle; past it Enqueue returns CommandUnsettled. Opt-in by feeding
//   it: enforced only once Settle (or EnforceWindow) was called.
// Values are COPIED at Enqueue (a C caller's buffers are not the queue's to hold), into storage reused across flushes.
class CommandQueue {
public:
    // `maxMessageBytes` 0: the catalog's limits.clientMessageBytes.
    CommandQueue(std::shared_ptr<const CatalogPlan> plan, std::function<double()> now, std::uint32_t maxMessageBytes = 0,
                 std::uint32_t firstSeq = 1);

    const CatalogPlan& Plan() const { return *plan_; }
    std::size_t PendingCount() const { return count_; }
    std::uint64_t RateLimitedCount() const { return dropped_; }
    std::uint64_t CoalescedCount() const { return coalesced_; }
    // Pending commands a flush dropped because they carry a realm-framed field and the session held no realm (SUB-30).
    std::uint64_t DroppedWithoutRealm() const { return unframed_; }
    std::uint32_t NextSeq() const { return seq_; }
    // Turns the window on before any SELF arrived: the Client does at every session, since it feeds every frame's SELF.
    void EnforceWindow() { fed_ = true; }

    // Seqs taken and not yet settled: queued, or sent and waiting for SELF.lastSeq.
    std::uint32_t UnsettledCount() const { return (seq_ - 1 - settled_) & 0xFFFF; }

    // Records the server's SELF.lastSeq (on a frame that carried SELF): every seq up to it is settled. One outside (settled, newest taken] - stale, or
    // another session's - is ignored. The first call turns the window on: a queue nobody feeds never locks (and is not protected).
    void Settle(std::uint32_t lastSeq)
    {
        fed_ = true;
        const std::uint32_t advance = (lastSeq - settled_) & 0xFFFF;
        if (advance != 0 && advance <= UnsettledCount())
        {
            settled_ = lastSeq & 0xFFFF;
        }
    }

    // Queues one command and returns its seq, CommandRateLimited, or CommandUnsettled. Throws std::invalid_argument for a field the command does not have,
    // std::out_of_range for a value the codec cannot represent (an enum outside its names, an over-cap string) and std::length_error for a
    // command that alone exceeds the message cap.
    std::int32_t Enqueue(const MessagePlan& type, std::span<const NamedValue> values);

    // Writes the pending commands as COMMANDS messages for `clientTick` — the newest server tick this client applied, never a predicted
    // one — over `frame` (the session's realm), hands each to `send`, then clears them. Returns the messages sent.
    int Flush(std::uint32_t clientTick, const std::function<void(std::span<const std::uint8_t>)>& send, const RealmFrame* frame);

    // Drops the pending commands unsent (a disconnect: their seqs are never acknowledged), counted in DiscardedCount. The window starts empty: no next
    // session settles what this one sent.
    void Clear()
    {
        discarded_ += count_;
        count_ = 0;
        settled_ = (seq_ - 1) & 0xFFFF;
    }

    // Commands Clear dropped unsent.
    std::uint64_t DiscardedCount() const { return discarded_; }

private:
    struct Pending {
        const MessagePlan* type = nullptr;
        std::uint32_t seq = 0;
        std::uint32_t bytes = 0;
        Vec<double> numbers;
        // 64-bit integer components (W32), as bit patterns.
        Vec<std::uint64_t> integers;
        Vec<char> text;
        Vec<NamedValue> values;

        // Member by member: std::swap would move through a temporary, and a container moved into one allocates in a checked (Debug)
        // standard library. The views in `values` follow their buffers, which a vector swap exchanges without moving.
        void Swap(Pending& other) noexcept
        {
            std::swap(type, other.type);
            std::swap(seq, other.seq);
            std::swap(bytes, other.bytes);
            numbers.swap(other.numbers);
            integers.swap(other.integers);
            text.swap(other.text);
            values.swap(other.values);
        }
    };

    struct Bucket {
        double tokens = 0;
        double lastMs = 0;
        bool started = false;
    };

    bool Take(const MessagePlan& type);
    void Copy(Pending& entry, std::span<const NamedValue> values);
    std::uint32_t Measure(const Pending& entry);
    static std::uint32_t HeaderBytes(std::size_t count);

    std::shared_ptr<const CatalogPlan> plan_;
    std::function<double()> now_;
    std::uint32_t maxMessageBytes_;
    std::uint32_t seq_;
    // The newest settled seq (SELF.lastSeq), or the seq before the first: the window is seq_ - 1 - settled_, serial.
    std::uint32_t settled_;
    bool fed_ = false;
    std::shared_ptr<const RealmFrame> measuringFrame_;
    WireWriter measuring_{512};
    WireWriter writer_{1024};
    // Per command wire index: the catalog command, for its delivery and rate.
    std::vector<const CatalogCommand*> commands_;
    std::vector<Bucket> buckets_;
    std::vector<Pending> pending_;
    Pending scratch_;
    std::size_t count_ = 0;
    std::vector<CommandInput> batch_;
    std::uint64_t dropped_ = 0;
    std::uint64_t coalesced_ = 0;
    std::uint64_t unframed_ = 0;
    std::uint64_t discarded_ = 0;
    // Per command wire index: 1 when the type carries a realm-framed field.
    std::vector<std::uint8_t> framed_;
};

}  // namespace typhon::client
