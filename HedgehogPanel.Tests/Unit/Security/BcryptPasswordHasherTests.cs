using System;
using HedgehogPanel.Application.Services;
using HedgehogPanel.Infrastructure.Security;
using HedgehogPanel.Tests.Integration.TestFixtures;
using Xunit;
using BCryptNet = BCrypt.Net.BCrypt;

namespace HedgehogPanel.Tests.Unit.Security;

public class BcryptPasswordHasherTests
{
    private const string Pepper = "a-pepper-of-at-least-thirty-two-bytes-long";

    [Fact]
    public void Hash_IsMarkedAsAPanelHash_AndVerifies()
    {
        var hasher = TestPasswords.NewHasher();

        var hash = hasher.Hash("correct horse battery staple");

        Assert.StartsWith(BcryptPasswordHasher.HashPrefix, hash);
        Assert.Equal(PasswordCheck.Succeeded, hasher.Verify("correct horse battery staple", hash));
    }

    [Fact]
    public void Verify_WithWrongPassword_Fails()
    {
        var hasher = TestPasswords.NewHasher();

        Assert.Equal(PasswordCheck.Failed, hasher.Verify("wrong password", hasher.Hash("right password")));
    }

    [Fact]
    public void Hash_OfTheSamePassword_DiffersEachTime()
    {
        var hasher = TestPasswords.NewHasher();

        Assert.NotEqual(hasher.Hash("same password"), hasher.Hash("same password"));
    }

    [Fact]
    public void Verify_HashFromPostgresCrypt_SucceedsAndAsksForReplacement()
    {
        var hasher = TestPasswords.NewHasher();
        // What PostgreSQL's crypt(password, gen_salt('bf')) stores: plain bcrypt of the password.
        var legacy = BCryptNet.HashPassword("old password", 4);

        Assert.Equal(PasswordCheck.SucceededNeedsRehash, hasher.Verify("old password", legacy));
        Assert.Equal(PasswordCheck.Failed, hasher.Verify("other password", legacy));
    }

    [Fact]
    public void Verify_HashWithLowerWorkFactor_AsksForReplacement()
    {
        var weak = TestPasswords.NewHasher(workFactor: 4);
        var stronger = TestPasswords.NewHasher(workFactor: 5);

        Assert.Equal(PasswordCheck.SucceededNeedsRehash, stronger.Verify("password1", weak.Hash("password1")));
    }

    [Fact]
    public void Verify_TellsApartPasswordsThatDifferOnlyAfter72Bytes()
    {
        var hasher = TestPasswords.NewHasher();
        var common = new string('x', 80);

        var hash = hasher.Hash(common + "A");

        Assert.Equal(PasswordCheck.Failed, hasher.Verify(common + "B", hash));
    }

    [Fact]
    public void Hash_WithPepper_IsMarkedAsPeppered_AndVerifies()
    {
        var hasher = TestPasswords.NewHasher(pepper: Pepper);

        var hash = hasher.Hash("peppered password");

        Assert.StartsWith(BcryptPasswordHasher.PepperedHashPrefix, hash);
        Assert.Equal(PasswordCheck.Succeeded, hasher.Verify("peppered password", hash));
    }

    [Fact]
    public void Verify_PepperedHash_WithoutThePepper_Fails()
    {
        var hash = TestPasswords.NewHasher(pepper: Pepper).Hash("peppered password");

        Assert.Equal(PasswordCheck.Failed, TestPasswords.NewHasher().Verify("peppered password", hash));
    }

    [Fact]
    public void Verify_PepperedHash_WithAnotherPepper_Fails()
    {
        var hash = TestPasswords.NewHasher(pepper: Pepper).Hash("peppered password");
        var other = TestPasswords.NewHasher(pepper: "another-pepper-that-is-also-long-enough!!");

        Assert.Equal(PasswordCheck.Failed, other.Verify("peppered password", hash));
    }

    [Fact]
    public void Verify_HashWithoutPepper_OnceAPepperIsOn_AsksForReplacement()
    {
        var hash = TestPasswords.NewHasher().Hash("plain password");

        Assert.Equal(PasswordCheck.SucceededNeedsRehash,
            TestPasswords.NewHasher(pepper: Pepper).Verify("plain password", hash));
    }

    [Theory]
    [InlineData("not-a-hash")]
    [InlineData("hh1$garbage")]
    [InlineData("hh1p$garbage")]
    [InlineData("$2a$garbage")]
    [InlineData("")]
    public void Verify_UnreadableHash_FailsWithoutThrowing(string stored)
    {
        var hasher = TestPasswords.NewHasher(pepper: Pepper);

        Assert.Equal(PasswordCheck.Failed, hasher.Verify("password", stored));
    }

    [Fact]
    public void Verify_LockedAccount_Fails()
    {
        var hasher = TestPasswords.NewHasher();

        Assert.Equal(PasswordCheck.Failed, hasher.Verify("admin123", DefaultAccounts.LockedForDefaultPassword));
        Assert.Equal(PasswordCheck.Failed, hasher.Verify(DefaultAccounts.LockedForDefaultPassword, DefaultAccounts.LockedForDefaultPassword));
    }

    [Fact]
    public void VerifyAgainstDummy_DoesNotThrow()
    {
        TestPasswords.NewHasher().VerifyAgainstDummy("anything");
    }

    [Fact]
    public void LowWorkFactor_OutsideDevelopment_IsRefused()
    {
        Assert.Throws<InvalidOperationException>(() => TestPasswords.NewHasher(workFactor: 4, environment: "Production"));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(32)]
    public void WorkFactor_OutsideWhatBcryptAccepts_IsRefused(int workFactor)
    {
        Assert.Throws<InvalidOperationException>(() => TestPasswords.NewHasher(workFactor: workFactor));
    }

    [Fact]
    public void DefaultWorkFactor_IsAcceptedInProduction()
    {
        // Constructing does not hash anything, so this stays fast despite the factor of 12.
        TestPasswords.NewHasher(workFactor: 12, environment: "Production");
    }
}
