#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    internal static class MailboxWire
    {
        // Allocated ranks-lane extension fields (50110-50119); 50110 is used by AncientRuinsRankingEntry.title_id.
        // MailEntry field 11 is occupied by F26 SocialMailService sender (fixed64) and field 1001 by OperatorMailService.
        // MailboxChangedPush field 4 is occupied by SoulBoneRobWireSchema fragment stacks.
        internal const int MailSourceField = 50111;
        internal const int SnapshotIdField = 50112;
        internal const int DefaultMaxChunkBytes = 48 * 1024;
        internal const int MaxChunkCount = 4096;
        internal const ulong MaxValidTimestampMs = 253402300799999UL;
        internal const int VictimMailAction = 7;

        internal static bool IsClaimCenterRankSource(string? source)
        {
            if (string.IsNullOrEmpty(source)) return false;
            return source == "beast-kill"
                || source == "beast-rank"
                || source == "dragon-rank"
                || source == "arena-rank"
                || source == "arena-ruler";
        }

        internal static bool IsAttachmentInvalid(MailAttachment? attachment)
        {
            return attachment == null
                || attachment.RewardType == 0
                || attachment.RewardType > int.MaxValue
                || attachment.DefinitionId == 0
                || attachment.DefinitionId > int.MaxValue
                || attachment.Quantity == 0UL
                || attachment.Quantity > int.MaxValue;
        }

        internal static bool IsEntryInvalid(
            ulong mailId,
            MailCategory category,
            string? title,
            string? content,
            ulong createdAtMs,
            ulong expiresAtMs,
            bool read,
            bool claimed,
            MailAction action,
            bool hasInvalidAttachment)
        {
            if (hasInvalidAttachment || mailId == 0UL) return true;
            if (category < MailCategory.System || category > MailCategory.Social) return true;
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(content)) return true;
            if (createdAtMs == 0UL || expiresAtMs < createdAtMs || createdAtMs > MaxValidTimestampMs) return true;
            if (claimed && !read) return true;
            // Local edition uses MailAction.Arena on reward mails (Arena/GodKing/Ruler) and action 7 on SoulBoneRob victim mails.
            if ((action < MailAction.Unspecified || action > MailAction.Arena) && (int)action != VictimMailAction) return true;
            return false;
        }

        internal static string ReadSource(MailEntry? mail)
        {
            if (mail == null) return string.Empty;
            var raw = mail.ToByteArray();
            using var input = new CodedInputStream(raw);
            string? found = null;
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (field != MailSourceField)
                {
                    input.SkipLastField();
                    continue;
                }
                if (found != null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                    throw new InvalidDataException("Invalid or duplicate MailEntry.source extension field 50111.");
                found = input.ReadString();
            }
            return found ?? string.Empty;
        }

        internal static MailEntry WriteSource(MailEntry mail, string? source)
        {
            if (mail == null) throw new ArgumentNullException(nameof(mail));
            var clean = StripField(mail.ToByteArray(), MailSourceField);
            if (string.IsNullOrEmpty(source))
                return MailEntry.Parser.ParseFrom(clean);

            using var buffer = new MemoryStream(clean.Length + source.Length + 8);
            buffer.Write(clean, 0, clean.Length);
            using (var output = new CodedOutputStream(buffer, leaveOpen: true))
            {
                output.WriteTag(MailSourceField, WireFormat.WireType.LengthDelimited);
                output.WriteString(source);
                output.Flush();
            }
            return MailEntry.Parser.ParseFrom(buffer.ToArray());
        }

        internal static ulong ReadSnapshotId(MailboxChangedPush? push)
        {
            if (push == null) return 0UL;
            return ReadSnapshotId(push.ToByteArray());
        }

        internal static ulong ReadSnapshotId(byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return 0UL;
            using var input = new CodedInputStream(payload);
            bool seen = false;
            ulong value = 0UL;
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (field != SnapshotIdField)
                {
                    input.SkipLastField();
                    continue;
                }
                if (seen || WireFormat.GetTagWireType(tag) != WireFormat.WireType.Fixed64)
                    throw new InvalidDataException("Invalid or duplicate MailboxChangedPush.snapshot_id extension field 50112.");
                seen = true;
                value = input.ReadFixed64();
            }
            return value;
        }

        internal static byte[] StampSnapshotId(byte[] pushPayload, ulong snapshotId)
        {
            if (pushPayload == null) throw new ArgumentNullException(nameof(pushPayload));
            var clean = StripField(pushPayload, SnapshotIdField);
            if (snapshotId == 0UL) return clean;
            using var buffer = new MemoryStream(clean.Length + 12);
            buffer.Write(clean, 0, clean.Length);
            using (var output = new CodedOutputStream(buffer, leaveOpen: true))
            {
                output.WriteTag(SnapshotIdField, WireFormat.WireType.Fixed64);
                output.WriteFixed64(snapshotId);
                output.Flush();
            }
            return buffer.ToArray();
        }

        internal static MailDomainBlock[] ChunkMailbox(MailDomainBlock? mailbox, int maxChunkBytes = DefaultMaxChunkBytes)
        {
            if (maxChunkBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxChunkBytes), "Chunk byte limit must be positive.");
            var mails = mailbox?.Baseline?.Mails;
            if (mails == null || mails.Count == 0)
                return new[] { new MailDomainBlock { Baseline = new MailboxBaseline { ChunkIndex = 0, ChunkCount = 1 } } };

            var groups = new List<List<MailEntry>>();
            var current = new List<MailEntry>();
            int currentBytes = 0;

            for (int i = 0; i < mails.Count; i++)
            {
                var entry = mails[i];
                int entryBytes = entry.CalculateSize() + 4;
                if (current.Count > 0 && currentBytes + entryBytes > maxChunkBytes)
                {
                    groups.Add(current);
                    current = new List<MailEntry>();
                    currentBytes = 0;
                }
                current.Add(entry.Clone());
                currentBytes += entryBytes;
            }
            if (current.Count > 0) groups.Add(current);
            if (groups.Count > MaxChunkCount)
                throw new InvalidOperationException("Mailbox chunk count exceeds maximum supported chunks (4096).");

            var result = new MailDomainBlock[groups.Count];
            uint total = checked((uint)groups.Count);
            for (int i = 0; i < groups.Count; i++)
            {
                var baseline = new MailboxBaseline { ChunkIndex = checked((uint)i), ChunkCount = total };
                foreach (var entry in groups[i])
                    baseline.Mails.Add(entry);
                result[i] = new MailDomainBlock { Baseline = baseline };
            }
            return result;
        }

        internal static byte[] DeriveChildOperationId(byte[] operationId, ulong mailId)
        {
            if (operationId == null || operationId.Length != 16)
                throw new InvalidOperationException("邮件领取幂等键无效。");
            var input = new byte[24];
            Buffer.BlockCopy(operationId, 0, input, 0, 16);
            ulong value = mailId;
            for (int i = 23; i >= 16; i--)
            {
                input[i] = (byte)value;
                value >>= 8;
            }
            byte[] hash;
            using (var sha = SHA256.Create())
                hash = sha.ComputeHash(input);
            var child = new byte[16];
            Buffer.BlockCopy(hash, 0, child, 0, 16);
            Buffer.BlockCopy(operationId, 0, child, 0, 6);
            child[6] = (byte)((child[6] & 0x0F) | 0x70);
            child[8] = (byte)((child[8] & 0x3F) | 0x80);
            return child;
        }

        internal static string FormatQuantity(long quantity)
        {
            if (quantity < 10000L)
                return "×" + quantity.ToString("N0", CultureInfo.InvariantCulture);
            decimal unit = quantity >= 100000000L ? 100000000m : 10000m;
            return "×" + Math.Round((decimal)quantity / unit, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture)
                + (unit == 100000000m ? "亿" : "万");
        }

        internal static string FormatTime(long createdAtSeconds)
        {
            if (createdAtSeconds <= 0L) return string.Empty;
            return DateTimeOffset.FromUnixTimeSeconds(createdAtSeconds).ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        private static byte[] StripField(byte[] raw, int strippedField)
        {
            using var clean = new MemoryStream(raw.Length);
            using var input = new CodedInputStream(raw);
            while (!input.IsAtEnd)
            {
                int start = checked((int)input.Position);
                uint tag = input.ReadTag();
                int field = WireFormat.GetTagFieldNumber(tag);
                input.SkipLastField();
                int end = checked((int)input.Position);
                if (field != strippedField)
                    clean.Write(raw, start, end - start);
            }
            return clean.ToArray();
        }
    }

    internal sealed class MailboxPushAssemblerCore
    {
        private ulong _activeId;
        private ulong _completedId;
        private ulong _highestStartedId;
        private MailDomainBlock?[]? _blocks;
        private int _received;

        internal MailDomainBlock[]? Add(byte[] payload)
        {
            var push = MailboxChangedPush.Parser.ParseFrom(payload);
            ulong snapshotId = MailboxWire.ReadSnapshotId(payload);
            return Add(push, snapshotId);
        }

        internal MailDomainBlock[]? Add(MailboxChangedPush? push, ulong snapshotId)
        {
            var block = push?.Mailbox;
            var baseline = block?.Baseline;
            if (block == null || baseline == null) return null;

            uint chunkCount = baseline.ChunkCount;
            uint chunkIndex = baseline.ChunkIndex;
            if (chunkCount == 0 || chunkCount > MailboxWire.MaxChunkCount || chunkIndex >= chunkCount)
                throw new InvalidOperationException("邮件推送分块游标无效。");

            if (snapshotId == 0UL)
            {
                if (chunkCount != 1 || chunkIndex != 0)
                    throw new InvalidOperationException("邮件多块推送缺少批次号。");
                Reset();
                return new[] { block.Clone() };
            }

            if (snapshotId <= _completedId || snapshotId < _highestStartedId)
                return null;

            if (chunkIndex == 0 && snapshotId != _activeId)
            {
                if (snapshotId == _highestStartedId)
                    return null;
                _highestStartedId = snapshotId;
                _activeId = snapshotId;
                _blocks = new MailDomainBlock[checked((int)chunkCount)];
                _received = 0;
            }

            if (_blocks == null || _activeId != snapshotId)
                return null;

            if (_blocks.Length != chunkCount || _blocks[chunkIndex] != null)
                throw new InvalidOperationException("邮件推送批次重复或不完整。");

            _blocks[chunkIndex] = block.Clone();
            _received++;
            if (_received != _blocks.Length)
                return null;

            var completed = new MailDomainBlock[_blocks.Length];
            for (int i = 0; i < completed.Length; i++)
                completed[i] = _blocks[i] ?? throw new InvalidOperationException("邮件推送分块缺失。");
            _completedId = _activeId;
            Reset();
            return completed;
        }

        internal void Reset()
        {
            _activeId = 0UL;
            _blocks = null;
            _received = 0;
        }

        internal void ResetConnection()
        {
            Reset();
            _completedId = 0UL;
            _highestStartedId = 0UL;
        }
    }
}
